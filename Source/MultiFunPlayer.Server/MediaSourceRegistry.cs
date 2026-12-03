using System.Diagnostics;
using System.Text.Json;
using MultiFunPlayer.Infrastructure.Media;
using MultiFunPlayer.Infrastructure.Storage;

namespace MultiFunPlayer.Server;

public enum MediaSourceOperationStatus
{
    Success,
    Invalid,
    NotFound,
    Conflict,
    Unavailable,
    Failed
}

public sealed record MediaSourceOperation(
    MediaSourceOperationStatus Status,
    MediaSourceResponse? Source = null,
    string? Error = null);

public sealed record MediaSourceDefinition(
    string Id,
    string Name,
    string Kind,
    string Endpoint,
    bool Enabled = true,
    bool AutoConnect = true,
    string? DeviceId = null,
    string? SecretRef = null,
    string? SecretValue = null);

public sealed record ExplicitMediaSeek(long Revision, long AcceptedTimestamp, TimeSpan Target);

public sealed record MediaClockSample(
    bool Connected,
    MediaClockResponse State,
    DateTimeOffset UpdatedAtUtc,
    long MonotonicTimestamp = 0,
    long SeekRevision = 0,
    long LastSuccessfulPollTimestamp = 0,
    TimeSpan? MaximumPollAge = null,
    bool HasActiveMedia = true,
    NetworkPlaybackObservation? Observation = null,
    long ConnectionEpoch = 0,
    bool SupportsObservedSeek = false,
    ExplicitMediaSeek? LastExplicitSeek = null)
{
    public bool IsStaleAt(long timestamp) => MaximumPollAge is { } maximum
        && (LastSuccessfulPollTimestamp == 0 || Stopwatch.GetElapsedTime(LastSuccessfulPollTimestamp, timestamp) >= maximum);
}

internal sealed record ObservedSeekDispatch(long AcceptedTimestamp, long SeekRevision);

/// <summary>
/// Persists media source configuration without persisting credentials. The
/// internal source and network-native Emby/Jellyfin/Plex/VLC/MPC/OFS sources are ready
/// in the headless host. Credentials are resolved from the host environment;
/// the registry never persists their values.
/// </summary>
public sealed class MediaSourceRegistry : IHostedService, IAsyncDisposable
{
    private const string StoreFile = "media-sources.json";
    private static readonly IReadOnlyDictionary<string, (string Integration, string Implementation)> Kinds
        = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["internal"] = ("direct", "ready"),
            ["emby"] = ("direct", "ready"),
            ["jellyfin"] = ("direct", "ready"),
            ["plex"] = ("direct", "ready"),
            ["vlc"] = ("direct", "ready"),
            ["mpc"] = ("direct", "ready"),
            ["ofs"] = ("direct", "ready"),
            ["mpv"] = ("external-proxy", "blocked"),
            ["potplayer"] = ("unsupported", "unsupported"),
            ["whirligig"] = ("external-proxy", "blocked"),
            ["deovr"] = ("external-proxy", "blocked"),
            ["heresphere"] = ("external-proxy", "blocked")
        };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, RuntimeSource> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly RootedFileStore? _config;
    private readonly ILogger<MediaSourceRegistry> _logger;
    private readonly IOfsMediaSourceAdapterFactory _ofsFactory;
    private readonly INetworkMediaSourceAdapterFactory _networkFactory;
    private readonly Func<MediaSourceDefinition, string?> _secretProvider;
    private bool _started;
    private bool _stopped;
    private int _disposed;
    private long _networkConnectionEpoch;

    public MediaSourceRegistry(StorageOptions storage, ILogger<MediaSourceRegistry> logger,
        IOfsMediaSourceAdapterFactory? ofsFactory = null,
        INetworkMediaSourceAdapterFactory? networkFactory = null,
        Func<MediaSourceDefinition, string?>? secretProvider = null)
    {
        _logger = logger;
        _ofsFactory = ofsFactory ?? new OfsMediaSourceAdapterFactory();
        _networkFactory = networkFactory ?? new NetworkMediaSourceAdapterFactory();
        _secretProvider = secretProvider ?? ResolveSecret;
        try
        {
            _config = new RootedFileStore(storage.ConfigRoot);
        }
        catch (IOException exception)
        {
            _logger.LogWarning(exception, "Media source persistence is unavailable.");
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogWarning(exception, "Media source persistence is unavailable.");
        }
    }

    public event Action? Changed;

    public IReadOnlyList<MediaSourceResponse> List()
    {
        _gate.Wait();
        try
        {
            return _sources.Values.Select(ToResponse).OrderBy(source => source.Id,
                StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool Contains(string id)
    {
        _gate.Wait();
        try { return _sources.ContainsKey(id); }
        finally { _gate.Release(); }
    }

    public string? GetKind(string id)
    {
        _gate.Wait();
        try { return _sources.TryGetValue(id, out var source) ? source.Definition.Kind : null; }
        finally { _gate.Release(); }
    }

    internal bool IsConnectedInternal(string id)
    {
        _gate.Wait();
        try { return _sources.TryGetValue(id, out var source) && source.Connected
                && source.Definition.Kind.Equals("internal", StringComparison.OrdinalIgnoreCase); }
        finally { _gate.Release(); }
    }

    public MediaClockSample? GetClock(string id)
    {
        _gate.Wait();
        try
        {
            if (!_sources.TryGetValue(id, out var source))
                return null;
            lock (source.ClockGate)
                return ToClockResponse(source) is { } state
                    ? new(source.Connected, state, source.MediaStateUpdatedAtUtc, source.MediaStateTimestamp,
                        source.SeekRevision, source.LastSuccessfulPollTimestamp, source.NetworkAdapter?.PlaybackSampleMaxAge,
                        source.LastNetworkMediaState != NetworkMediaState.Empty, source.LastObservation,
                        source.NetworkConnectionEpoch, source.NetworkAdapter?.SupportsObservedSeek is true, source.LastExplicitSeek)
                    : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_started)
                return;
            _started = true;
            if (_config is null)
                return;

            List<MediaSourceDefinition>? definitions;
            try
            {
                definitions = await _config.ReadJsonAsync<List<MediaSourceDefinition>>(StoreFile,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                definitions = [];
            }
            catch (JsonException exception)
            {
                _logger.LogError(exception, "Ignoring malformed media source configuration.");
                definitions = [];
            }

            foreach (var definition in definitions ?? [])
            {
                var validation = Validate(definition);
                if (validation is not null)
                {
                    _logger.LogWarning("Ignoring media source {SourceId}: {Reason}", definition.Id, validation);
                    continue;
                }
                var source = new RuntimeSource(definition);
                _sources.Add(definition.Id, source);
                if (definition.Enabled && definition.AutoConnect)
                    await ConnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _stopped = true;
            foreach (var source in _sources.Values)
                await DisconnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MediaSourceOperation> CreateAsync(MediaSourceDefinition definition,
        CancellationToken cancellationToken = default)
    {
        var validation = Validate(definition);
        if (validation is not null)
            return new(MediaSourceOperationStatus.Invalid, Error: validation);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_sources.ContainsKey(definition.Id))
                return new(MediaSourceOperationStatus.Conflict, Error: "A media source with this id already exists.");
            if (_config is null)
                return new(MediaSourceOperationStatus.Unavailable, Error: "The configured root is not writable.");
            var source = new RuntimeSource(definition);
            _sources.Add(definition.Id, source);
            await PersistLockedAsync(cancellationToken).ConfigureAwait(false);
            if (definition.Enabled && definition.AutoConnect)
                await ConnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
            // Persistence is successful even when an optional network adapter
            // is unavailable. The lifecycle endpoint reports that connection
            // failure separately without losing the configured source.
            return new(MediaSourceOperationStatus.Success, ToResponse(source), source.LastError);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _sources.Remove(definition.Id);
            return new(MediaSourceOperationStatus.Unavailable, Error: exception.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MediaSourceOperation> UpdateAsync(string id, MediaSourceDefinition definition,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(id, definition.Id, StringComparison.OrdinalIgnoreCase))
            return new(MediaSourceOperationStatus.Invalid, Error: "The route id must match the source id.");
        var validation = Validate(definition);
        if (validation is not null)
            return new(MediaSourceOperationStatus.Invalid, Error: validation);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_sources.ContainsKey(id))
                return new(MediaSourceOperationStatus.NotFound, Error: "Media source not found.");
            if (_config is null)
                return new(MediaSourceOperationStatus.Unavailable, Error: "The configured root is not writable.");
            // SecretRef is intentionally absent from API responses. Preserve
            // it when a normal edit omits the optional environment variable
            // name, so editing another field cannot clear credentials.
            if (definition.SecretRef is null && _sources[id].Definition.SecretRef is not null)
                definition = definition with { SecretRef = _sources[id].Definition.SecretRef };
            // A blank secret value means "keep the existing stored value", so a
            // normal edit cannot clear the credential. The value itself is never
            // returned by the API; only a masked hint is.
            if (string.IsNullOrWhiteSpace(definition.SecretValue)
                && _sources[id].Definition.SecretValue is not null)
                definition = definition with { SecretValue = _sources[id].Definition.SecretValue };
            await DisconnectLockedAsync(_sources[id], cancellationToken).ConfigureAwait(false);
            var source = new RuntimeSource(definition);
            _sources[id] = source;
            await PersistLockedAsync(cancellationToken).ConfigureAwait(false);
            if (definition.Enabled && definition.AutoConnect)
                await ConnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
            return new(MediaSourceOperationStatus.Success, ToResponse(source), source.LastError);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(MediaSourceOperationStatus.Unavailable, Error: exception.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MediaSourceOperation> DeleteAsync(string id,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_sources.TryGetValue(id, out var source))
                return new(MediaSourceOperationStatus.NotFound, Error: "Media source not found.");
            if (_config is null)
                return new(MediaSourceOperationStatus.Unavailable, Error: "The configured root is not writable.");
            await DisconnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
            _sources.Remove(id);
            await PersistLockedAsync(cancellationToken).ConfigureAwait(false);
            return new(MediaSourceOperationStatus.Success);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(MediaSourceOperationStatus.Unavailable, Error: exception.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<MediaSourceOperation> ConnectAsync(string id, CancellationToken cancellationToken = default)
        => RunLifecycleAsync(id, true, cancellationToken);

    public Task<MediaSourceOperation> DisconnectAsync(string id, CancellationToken cancellationToken = default)
        => RunLifecycleAsync(id, false, cancellationToken);

    public async Task<MediaSourceOperation> TestAsync(MediaSourceDefinition definition,
        CancellationToken cancellationToken = default)
    {
        var validation = Validate(definition);
        if (validation is not null)
            return new(MediaSourceOperationStatus.Invalid, Error: validation);
        var source = new RuntimeSource(definition with { Enabled = true, AutoConnect = false });
        try
        {
            await ConnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
            return new(source.Connected ? MediaSourceOperationStatus.Success : MediaSourceOperationStatus.Failed,
                ToResponse(source), source.LastError);
        }
        finally
        {
            await DisconnectLockedAsync(source, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<MediaSourceOperation> TestAsync(string id,
        CancellationToken cancellationToken = default)
    {
        MediaSourceDefinition definition;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_sources.TryGetValue(id, out var source))
                return new(MediaSourceOperationStatus.NotFound, Error: "Media source not found.");
            definition = source.Definition;
        }
        finally
        {
            _gate.Release();
        }
        return await TestAsync(definition, cancellationToken).ConfigureAwait(false);
    }

    public Task<MediaSourceOperation> PlayAsync(string id, CancellationToken cancellationToken = default)
        => SendCommandAsync(id, MediaSourceCommand.Play, null, null, cancellationToken);

    public Task<MediaSourceOperation> PauseAsync(string id, CancellationToken cancellationToken = default)
        => SendCommandAsync(id, MediaSourceCommand.Pause, null, null, cancellationToken);

    public Task<MediaSourceOperation> SeekAsync(string id, TimeSpan position,
        CancellationToken cancellationToken = default)
    {
        if (position < TimeSpan.Zero || !double.IsFinite(position.TotalSeconds))
            return Task.FromResult(new MediaSourceOperation(MediaSourceOperationStatus.Invalid,
                Error: "position must be a finite non-negative duration."));
        return SendCommandAsync(id, MediaSourceCommand.Seek, position, null, cancellationToken);
    }

    internal Task<MediaSourceOperation> SeekFromNavigationAsync(string id, TimeSpan position,
        MediaClockSample expected, CancellationToken cancellationToken)
        => SendCommandAsync(id, MediaSourceCommand.Seek, position, null, cancellationToken, expected);

    // Do not hold the registry gate across network I/O: other sources keep moving.
    // Unlike a regular seek, this path never installs a guessed media position.
    internal async Task<ObservedSeekDispatch?> SendObservedSeekAsync(string id, TimeSpan position,
        MediaClockSample expected, bool requirePlaying, CancellationToken cancellationToken)
    {
        RuntimeSource source;
        NetworkMediaSourceAdapter adapter;
        var expectedState = expected.Observation?.State;
        if (expectedState is null || expected.ConnectionEpoch == 0 || !expected.SupportsObservedSeek)
            return null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_sources.TryGetValue(id, out var slot) || !slot.Connected || slot.SegmentSeekInFlight
                || slot.NetworkAdapter is not { SupportsObservedSeek: true } current)
                return null;
            lock (slot.ClockGate)
                if (!SeekStillMatches(slot, expected, expectedState, requirePlaying)) return null;
            source = slot;
            adapter = current;
            source.SegmentSeekInFlight = true;
        }
        finally { _gate.Release(); }

        var accepted = 0L;
        try
        {
            await adapter.SendObservedSeekAsync(position, expectedState, requirePlaying, cancellationToken).ConfigureAwait(false);
            accepted = Stopwatch.GetTimestamp();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            _logger.LogDebug(error, "Observed segment seek failed for {SourceId}.", id);
        }

        ObservedSeekDispatch? result = null;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            source.SegmentSeekInFlight = false;
            if (accepted != 0 && !cancellationToken.IsCancellationRequested
                && _sources.TryGetValue(id, out var current) && ReferenceEquals(source, current)
                && ReferenceEquals(adapter, source.NetworkAdapter) && source.Connected)
                lock (source.ClockGate)
                    if (SeekStillMatches(source, expected, expectedState, requirePlaying: false))
                        result = new(accepted, ++source.SeekRevision);
        }
        finally { _gate.Release(); }
        Changed?.Invoke(); // wake a paused route that is waiting on position telemetry
        return result;
    }

    private static bool SeekStillMatches(RuntimeSource source, MediaClockSample expected, NetworkMediaState expectedState,
        bool requirePlaying)
        => source.NetworkConnectionEpoch == expected.ConnectionEpoch && source.SeekRevision == expected.SeekRevision
            && source.LastObservation is { State: var state } && state != NetworkMediaState.Empty
            && NetworkMediaSourceAdapter.SameMedia(state, expectedState) && (!requirePlaying || state.Playing)
            && (expected.MaximumPollAge is not { } maximum || !PollStale(source, maximum, Stopwatch.GetTimestamp()));

    public Task<MediaSourceOperation> SetPlaybackSpeedAsync(string id, double playbackSpeed,
        CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(playbackSpeed) || playbackSpeed is < 0.25 or > 4)
            return Task.FromResult(new MediaSourceOperation(MediaSourceOperationStatus.Invalid,
                Error: "playbackSpeed must be between 0.25 and 4."));
        return SendCommandAsync(id, MediaSourceCommand.SetPlaybackSpeed, null, playbackSpeed,
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Dispose();
        }
    }

    private async Task<MediaSourceOperation> RunLifecycleAsync(string id, bool connect,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_sources.TryGetValue(id, out var source))
                return new(MediaSourceOperationStatus.NotFound, Error: "Media source not found.");
            if (connect)
                await ConnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
            else
                await DisconnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
            return new(source.LastError is null ? MediaSourceOperationStatus.Success : MediaSourceOperationStatus.Failed,
                ToResponse(source), source.LastError);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<MediaSourceOperation> SendCommandAsync(string id, MediaSourceCommand command,
        TimeSpan? position, double? playbackSpeed, CancellationToken cancellationToken,
        MediaClockSample? expected = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_sources.TryGetValue(id, out var source))
                return new(MediaSourceOperationStatus.NotFound, Error: "Media source not found.");
            if (!source.Connected)
                return new(MediaSourceOperationStatus.Failed, ToResponse(source),
                    "The media source is not connected.");

            if (source.SegmentSeekInFlight && command == MediaSourceCommand.Seek)
                return new(MediaSourceOperationStatus.Invalid, Error: "An observed segment seek is already being sent.");
            if (expected is not null)
            {
                lock (source.ClockGate)
                {
                    var now = ToClockResponse(source);
                    if (now is null || now.SessionId != expected.State.SessionId || now.DeviceId != expected.State.DeviceId
                        || now.MediaId != expected.State.MediaId || now.Path != expected.State.Path
                        || now.DurationSeconds != expected.State.DurationSeconds || source.SeekRevision != expected.SeekRevision
                        || (expected.MaximumPollAge is { } maximum && (source.LastSuccessfulPollTimestamp == 0
                            || Stopwatch.GetElapsedTime(source.LastSuccessfulPollTimestamp) >= maximum)))
                        return new(MediaSourceOperationStatus.Invalid, Error: "The media clock changed before navigation could dispatch.");
                }
            }

            try
            {
                switch (command)
                {
                    case MediaSourceCommand.Play:
                    case MediaSourceCommand.Pause:
                        var playing = command == MediaSourceCommand.Play;
                        if (source.Adapter is not null)
                            await source.Adapter.SendPlayAsync(playing, cancellationToken).ConfigureAwait(false);
                        else if (source.NetworkAdapter is not null)
                            await source.NetworkAdapter.SendPlayAsync(playing, cancellationToken).ConfigureAwait(false);
                        else
                            return new(MediaSourceOperationStatus.Failed, ToResponse(source),
                                "This connected media source does not expose playback controls.");
                        UpdatePlaying(source, playing);
                        break;
                    case MediaSourceCommand.Seek:
                        if (position is null)
                            return new(MediaSourceOperationStatus.Invalid, ToResponse(source),
                                "A seek position is required.");
                        NetworkMediaState? pinnedMedia = null;
                        if (source.Adapter is not null)
                            await source.Adapter.SendSeekAsync(position.Value, cancellationToken).ConfigureAwait(false);
                        else if (source.NetworkAdapter is { } network)
                        {
                            if (network.SupportsObservedSeek)
                            {
                                lock (source.ClockGate)
                                    pinnedMedia = expected?.Observation?.State ?? source.LastObservation?.State;
                            }
                            if (pinnedMedia is not null)
                                await network.SendObservedSeekAsync(position.Value, pinnedMedia, requirePlaying: false, cancellationToken)
                                    .ConfigureAwait(false);
                            else
                                await network.SendSeekAsync(position.Value, cancellationToken).ConfigureAwait(false);
                        }
                        else
                            return new(MediaSourceOperationStatus.Failed, ToResponse(source),
                                "This connected media source does not expose playback controls.");
                        if (!UpdatePosition(source, position.Value, pinnedMedia, Stopwatch.GetTimestamp()))
                            return new(MediaSourceOperationStatus.Invalid, Error: "The media changed while the seek was being sent.");
                        break;
                    case MediaSourceCommand.SetPlaybackSpeed:
                        if (playbackSpeed is null)
                            return new(MediaSourceOperationStatus.Invalid, ToResponse(source),
                                "A playback speed is required.");
                        if (source.Adapter is null)
                            return new(MediaSourceOperationStatus.Failed, ToResponse(source),
                                "This connected media source does not expose playback speed controls.");
                        await source.Adapter.SendPlaybackSpeedAsync(playbackSpeed.Value, cancellationToken)
                            .ConfigureAwait(false);
                        UpdatePlaybackSpeed(source, playbackSpeed.Value);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(command));
                }

                source.LastError = null;
                return new(MediaSourceOperationStatus.Success, ToResponse(source));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                source.LastError = $"{command.ToString().ToLowerInvariant()} failed: {exception.Message}";
                _logger.LogWarning(exception, "Media source command {Command} failed for {SourceId}.",
                    command, source.Definition.Id);
                return new(MediaSourceOperationStatus.Failed, ToResponse(source), source.LastError);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_stopped)
                return;
            _stopped = true;
            foreach (var source in _sources.Values)
                await DisconnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ConnectLockedAsync(RuntimeSource source, CancellationToken cancellationToken)
    {
        var capability = Kinds[source.Definition.Kind];
        if (capability.Implementation == "ready")
        {
            if (source.Definition.Kind.Equals("ofs", StringComparison.OrdinalIgnoreCase))
            {
                await DisconnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
                OfsWebSocketMediaAdapter? adapter = null;
                try
                {
                    adapter = _ofsFactory.Create(new Uri(source.Definition.Endpoint));
                    source.Adapter = adapter;
                    adapter.MessageReceived += message =>
                    {
                        if (ReferenceEquals(source.Adapter, adapter)) HandleOfsMessage(source, message);
                    };
                    adapter.ConnectionStateChanged += state =>
                    {
                        if (state is not (OfsConnectionState.Disconnected or OfsConnectionState.Faulted)
                            || !ReferenceEquals(source.Adapter, adapter)) return;
                        source.Connected = false;
                        Changed?.Invoke();
                    };
                    await adapter.ConnectAsync(cancellationToken).ConfigureAwait(false);
                    source.Connected = true;
                    Changed?.Invoke();
                    source.LastError = null;
                    return;
                }
                catch (Exception exception)
                {
                    source.Connected = false;
                    source.LastError = exception is OfsAdapterException ofs
                        ? $"OFS WebSocket {ofs.Operation} failed: {ofs.InnerException?.Message ?? ofs.Message}"
                        : $"OFS WebSocket connection failed: {exception.Message}";
                    _logger.LogWarning(exception, "OFS media source {SourceId} could not connect to {Endpoint}.",
                        source.Definition.Id, source.Definition.Endpoint);
                    source.Adapter = null;
                    if (adapter is not null)
                    {
                        try { await adapter.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception disposeException)
                        {
                            _logger.LogDebug(disposeException, "OFS adapter cleanup failed for {SourceId}.",
                                source.Definition.Id);
                        }
                    }
                    return;
                }
            }
            if (TryGetNetworkKind(source.Definition.Kind, out var networkKind))
            {
                await DisconnectLockedAsync(source, cancellationToken).ConfigureAwait(false);
                NetworkMediaSourceAdapter? adapter = null;
                try
                {
                    var token = _secretProvider(source.Definition);
                    adapter = _networkFactory.Create(networkKind, new Uri(source.Definition.Endpoint),
                        token, source.Definition.DeviceId);
                    source.NetworkAdapter = adapter;
                    source.NetworkConnectionEpoch = Interlocked.Increment(ref _networkConnectionEpoch);
                    adapter.PlaybackObserved += observation =>
                    {
                        if (ReferenceEquals(source.NetworkAdapter, adapter))
                            HandleNetworkState(source, observation, adapter.PlaybackSampleMaxAge);
                    };
                    adapter.ConnectionStateChanged += state =>
                    {
                        if (state is not (NetworkMediaConnectionState.Disconnected or NetworkMediaConnectionState.Faulted)
                            || !ReferenceEquals(source.NetworkAdapter, adapter)) return;
                        source.Connected = false;
                        if (state == NetworkMediaConnectionState.Faulted)
                            source.LastError = adapter.LastError;
                        Changed?.Invoke();
                    };
                    await adapter.ConnectAsync(cancellationToken).ConfigureAwait(false);
                    source.Connected = true;
                    Changed?.Invoke();
                    source.LastError = null;
                    return;
                }
                catch (Exception exception)
                {
                    source.Connected = false;
                    source.LastError = exception is NetworkMediaSourceAdapterException network
                        ? $"{network.Protocol} {network.Operation} failed: {network.InnerException?.Message ?? network.Message}"
                        : $"{source.Definition.Kind} connection failed: {exception.Message}";
                    _logger.LogWarning(exception, "{Kind} media source {SourceId} could not connect to {Endpoint}.",
                        source.Definition.Kind, source.Definition.Id, source.Definition.Endpoint);
                    source.NetworkAdapter = null;
                    if (adapter is not null)
                    {
                        try { await adapter.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception disposeException)
                        {
                            _logger.LogDebug(disposeException, "Network adapter cleanup failed for {SourceId}.",
                                source.Definition.Id);
                        }
                    }
                    return;
                }
            }
            source.Connected = true;
            Changed?.Invoke();
            source.LastError = null;
            return;
        }

        source.Connected = false;
        source.LastError = capability.Implementation == "blocked"
            ? "This source requires an external player/proxy and is not available in the headless host."
            : "The network media adapter is described but not wired in this server version.";
    }

    private void HandleOfsMessage(RuntimeSource source, OfsMediaEvent message)
    {
        if (message.Kind == OfsMediaEventKind.ProtocolError)
        {
            source.LastError = message.Error;
            return;
        }

        bool changed;
        lock (source.ClockGate)
        {
            source.LastError = null;
            changed = source.LastMediaState != message.State;
            source.LastMediaState = message.State;
            TouchMediaClock(source, Stopwatch.GetTimestamp());
        }
        if (changed) Changed?.Invoke();
    }

    private void HandleNetworkState(RuntimeSource source, NetworkPlaybackObservation observation, TimeSpan maximumAge)
    {
        var state = observation.State;
        var now = Stopwatch.GetTimestamp();
        bool changed;
        lock (source.ClockGate)
        {
            changed = source.LastNetworkMediaState != state || PollStale(source, maximumAge, now);
            source.LastNetworkMediaState = state;
            source.LastObservation = observation;
            source.LastError = null;
            source.LastSuccessfulPollTimestamp = now;
            TouchMediaClock(source, now);
        }
        if (changed) Changed?.Invoke();
    }

    private void UpdatePlaying(RuntimeSource source, bool playing)
    {
        lock (source.ClockGate)
        {
            if (source.LastNetworkMediaState is { } network)
                source.LastNetworkMediaState = network with { Playing = playing };
            if (source.LastMediaState is { } ofs)
                source.LastMediaState = ofs with { Playing = playing };
            TouchMediaClock(source, Stopwatch.GetTimestamp());
        }
        Changed?.Invoke();
    }

    private bool UpdatePosition(RuntimeSource source, TimeSpan position, NetworkMediaState? pinnedMedia, long accepted)
    {
        lock (source.ClockGate)
        {
            if (pinnedMedia is not null && (source.LastObservation is not { State: var actual }
                || !NetworkMediaSourceAdapter.SameMedia(pinnedMedia, actual))) return false;
            var revision = ++source.SeekRevision;
            source.LastExplicitSeek = pinnedMedia is null ? null :
                new(revision, accepted, position > pinnedMedia.Duration ? pinnedMedia.Duration : position);
            if (source.LastNetworkMediaState is { } network)
                source.LastNetworkMediaState = network with { Position = position };
            if (source.LastMediaState is { } ofs)
                source.LastMediaState = ofs with { Position = position };
            TouchMediaClock(source, accepted);
        }
        Changed?.Invoke();
        return true;
    }

    private void UpdatePlaybackSpeed(RuntimeSource source, double playbackSpeed)
    {
        lock (source.ClockGate)
        {
            if (source.LastMediaState is { } ofs)
                source.LastMediaState = ofs with { PlaybackSpeed = playbackSpeed };
            TouchMediaClock(source, Stopwatch.GetTimestamp());
        }
        Changed?.Invoke();
    }

    private static void TouchMediaClock(RuntimeSource source, long timestamp)
    {
        source.MediaStateUpdatedAtUtc = DateTimeOffset.UtcNow;
        source.MediaStateTimestamp = timestamp;
    }

    private static bool PollStale(RuntimeSource source, TimeSpan maximumAge, long now)
        => source.LastSuccessfulPollTimestamp == 0
            || Stopwatch.GetElapsedTime(source.LastSuccessfulPollTimestamp, now) >= maximumAge;

    private async Task DisconnectLockedAsync(RuntimeSource source, CancellationToken cancellationToken)
    {
        var ofsAdapter = source.Adapter;
        var networkAdapter = source.NetworkAdapter;
        source.Adapter = null;
        source.NetworkAdapter = null;
        source.Connected = false;
        lock (source.ClockGate)
        {
            source.LastMediaState = null;
            source.LastNetworkMediaState = null;
            source.LastObservation = null;
            source.LastExplicitSeek = null;
            source.LastSuccessfulPollTimestamp = 0;
        }
        Changed?.Invoke();
        if (ofsAdapter is not null)
        {
            try { await ofsAdapter.DisconnectAsync(cancellationToken).ConfigureAwait(false); }
            finally { await ofsAdapter.DisposeAsync().ConfigureAwait(false); }
        }
        if (networkAdapter is not null)
        {
            try { await networkAdapter.DisconnectAsync(cancellationToken).ConfigureAwait(false); }
            finally { await networkAdapter.DisposeAsync().ConfigureAwait(false); }
        }
    }

    private async Task PersistLockedAsync(CancellationToken cancellationToken)
    {
        if (_config is null)
            throw new IOException("The configured root is not writable.");
        var definitions = _sources.Values.Select(source => source.Definition)
            .OrderBy(source => source.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        await _config.WriteJsonAsync(StoreFile, definitions, cancellationToken).ConfigureAwait(false);
    }

    private static string? Validate(MediaSourceDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Id) || definition.Id.Length > 64
            || definition.Id.Any(character => !char.IsLetterOrDigit(character) && character is not ('-' or '_')))
            return "id must contain only letters, numbers, '-' or '_', and be at most 64 characters.";
        if (string.IsNullOrWhiteSpace(definition.Name) || definition.Name.Length > 120)
            return "name is required and must be at most 120 characters.";
        if (!Kinds.ContainsKey(definition.Kind))
            return "kind is not a supported media source capability.";
        if (definition.Endpoint.Length > 2048 || definition.Endpoint.Contains('\0'))
            return "endpoint is invalid or too long.";
        if (definition.Kind.Equals("internal", StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.IsNullOrWhiteSpace(definition.Endpoint))
            return "a network endpoint is required for this source kind.";
        if (!Uri.TryCreate(definition.Endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "ws" or "wss")
            || !string.IsNullOrEmpty(uri.UserInfo))
            return "network endpoint must use http(s) or ws(s) without embedded credentials.";
        if (TryGetNetworkKind(definition.Kind, out _) && uri.Scheme is not ("http" or "https"))
            return "Network media endpoints must use http(s).";
        if (definition.Kind.Equals("ofs", StringComparison.OrdinalIgnoreCase)
            && uri.Scheme is not ("ws" or "wss"))
            return "OFS endpoints must use ws(s).";
        if (definition.Endpoint.Contains("token=", StringComparison.OrdinalIgnoreCase)
            || definition.Endpoint.Contains("password=", StringComparison.OrdinalIgnoreCase)
            || definition.Endpoint.Contains("api-key=", StringComparison.OrdinalIgnoreCase))
            return "credentials must not be embedded in the endpoint.";
        if (definition.DeviceId is { Length: > 256 })
            return "deviceId must be at most 256 characters.";
        if (definition.SecretRef is { Length: > 128 }
            || (definition.SecretRef is not null && !IsEnvironmentVariableName(definition.SecretRef)))
            return "secretRef must be a valid environment variable name.";
        if (definition.SecretValue is { Length: > 4096 })
            return "secret value must be at most 4096 characters.";
        return null;
    }

    private static bool TryGetNetworkKind(string kind, out NetworkMediaSourceKind networkKind)
    {
        networkKind = kind.ToLowerInvariant() switch
        {
            "emby" => NetworkMediaSourceKind.Emby,
            "jellyfin" => NetworkMediaSourceKind.Jellyfin,
            "plex" => NetworkMediaSourceKind.Plex,
            "vlc" => NetworkMediaSourceKind.Vlc,
            "mpc" => NetworkMediaSourceKind.Mpc,
            _ => default
        };
        return kind.Equals("emby", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("jellyfin", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("plex", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("vlc", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("mpc", StringComparison.OrdinalIgnoreCase);
    }

    private static string MaskSecret(string value)
        => value.Length <= 4 ? "\u2022\u2022\u2022\u2022" : "\u2022\u2022\u2022\u2022" + value[^4..];

    private static string? ResolveSecret(MediaSourceDefinition definition)
    {
        // A secret value saved through the web control room takes precedence;
        // otherwise fall back to the host environment variable reference.
        if (!string.IsNullOrWhiteSpace(definition.SecretValue))
            return definition.SecretValue;
        var environmentName = definition.SecretRef;
        if (string.IsNullOrWhiteSpace(environmentName))
        {
            environmentName = definition.Kind.ToLowerInvariant() switch
            {
                "emby" => "MFP_EMBY_API_KEY",
                "jellyfin" => "MFP_JELLYFIN_API_KEY",
                "plex" => "MFP_PLEX_TOKEN",
                "vlc" => "MFP_VLC_PASSWORD",
                _ => null
            };
        }
        return environmentName is null ? null : Environment.GetEnvironmentVariable(environmentName);
    }

    private static bool IsEnvironmentVariableName(string value)
        => value.Length > 0 && (char.IsLetter(value[0]) || value[0] == '_')
            && value.Skip(1).All(character => char.IsLetterOrDigit(character) || character == '_');

    private static MediaSourceResponse ToResponse(RuntimeSource source)
    {
        var capability = Kinds[source.Definition.Kind];
        var hasSecret = !string.IsNullOrWhiteSpace(source.Definition.SecretValue);
        lock (source.ClockGate)
            return new(source.Definition.Id, source.Definition.Name, source.Definition.Kind,
                source.Definition.Endpoint, source.Definition.Enabled, source.Definition.AutoConnect,
                capability.Integration, capability.Implementation, source.Connected, source.LastError,
                ToClockResponse(source), source.Definition.DeviceId, ControlsFor(source),
                hasSecret, hasSecret ? MaskSecret(source.Definition.SecretValue!) : null,
                source.Connected && source.NetworkAdapter is { } adapter
                    && PollStale(source, adapter.PlaybackSampleMaxAge, Stopwatch.GetTimestamp()));
    }

    private static MediaClockResponse? ToClockResponse(RuntimeSource source)
        => source.LastNetworkMediaState is { } network ? new MediaClockResponse(
            network.SessionId, network.DeviceId, network.MediaId, network.Path,
            network.Playing, network.Duration.TotalSeconds, network.Position.TotalSeconds,
            network.PlaybackSpeed, network.ContentType) : source.LastMediaState is { } ofs ? new MediaClockResponse(
            null, null, null, ofs.Path, ofs.Playing, ofs.Duration.TotalSeconds,
            ofs.Position.TotalSeconds, ofs.PlaybackSpeed, null) : null;

    private static MediaControlCapabilitiesResponse ControlsFor(RuntimeSource source)
    {
        var internalSource = source.Definition.Kind.Equals("internal", StringComparison.OrdinalIgnoreCase);
        var ready = Kinds[source.Definition.Kind].Implementation == "ready" && !internalSource;
        return new(ready, ready, ready && source.Definition.Kind.Equals("ofs",
            StringComparison.OrdinalIgnoreCase), ready || internalSource);
    }

    private sealed class RuntimeSource(MediaSourceDefinition definition)
    {
        public MediaSourceDefinition Definition { get; } = definition;
        public object ClockGate { get; } = new();
        public bool Connected { get; set; }
        public string? LastError { get; set; }
        public OfsWebSocketMediaAdapter? Adapter { get; set; }
        public OfsMediaState? LastMediaState { get; set; }
        public NetworkMediaSourceAdapter? NetworkAdapter { get; set; }
        public NetworkMediaState? LastNetworkMediaState { get; set; }
        public NetworkPlaybackObservation? LastObservation { get; set; }
        public ExplicitMediaSeek? LastExplicitSeek { get; set; }
        public long NetworkConnectionEpoch { get; set; }
        public bool SegmentSeekInFlight { get; set; }
        public DateTimeOffset MediaStateUpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
        public long MediaStateTimestamp { get; set; } = System.Diagnostics.Stopwatch.GetTimestamp();
        public long SeekRevision { get; set; }
        public long LastSuccessfulPollTimestamp { get; set; }
    }

    private enum MediaSourceCommand
    {
        Play,
        Pause,
        Seek,
        SetPlaybackSpeed
    }
}
