using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Storage;

namespace MultiFunPlayer.Server;

public enum RuntimeRoutingOperationStatus
{
    Success,
    Invalid,
    Unavailable
}

public sealed record RuntimeRoutingOperation(
    RuntimeRoutingOperationStatus Status,
    IReadOnlyList<RuntimeSourceRouteResponse>? Routes = null,
    string? Error = null);

public sealed record RuntimeSourceRouteDefinition(
    string SourceId,
    string[] OutputIds,
    bool LoopEnabled = false,
    string? ScriptId = null,
    string ScriptMatchMode = "global",
    bool? SyncOnScriptResourceChanged = null,
    string[]? DetachedScriptAxes = null);

public enum RouteNavigationStatus { Success, Missing, Conflict, Rejected }

public sealed record RouteNavigationResult(RouteNavigationStatus Status, string? Error = null,
    string? ScriptId = null, double? PositionSeconds = null);

public sealed record RouteSegmentLoopResult(RouteNavigationStatus Status, double? StartSeconds = null,
    double? EndSeconds = null, string? Error = null, string? OwnerSourceId = null, string? Phase = null);

public sealed class RuntimeRoutingRegistry : IHostedService, IAsyncDisposable
{
    private const string StoreFile = "runtime-routes.json";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly MediaSourceRegistry _sources;
    private readonly OutputTargetRegistry _outputs;
    private readonly ScriptCatalog _scripts;
    private readonly RuntimeScriptMatcher _matcher;
    private readonly ILogger<RuntimeRoutingRegistry> _logger;
    private readonly RootedFileStore? _config;
    private RuntimeSourceRouteDefinition[] _routes = [];
    private int _disposed;
    private InternalSegmentBinding? _internalSegment;
    private readonly ConcurrentDictionary<string, ExternalSegmentBinding> _externalSegments = new(StringComparer.OrdinalIgnoreCase);
    private long _externalSegmentGeneration;

    private sealed record InternalSegmentBinding(RuntimeSourceRouteDefinition Route, HeadlessPlayerEngine Engine);

    public RuntimeRoutingRegistry(StorageOptions storage, MediaSourceRegistry sources,
        OutputTargetRegistry outputs, ScriptCatalog scripts, RuntimeScriptMatcher matcher,
        ILogger<RuntimeRoutingRegistry> logger)
    {
        _sources = sources;
        _outputs = outputs;
        _scripts = scripts;
        _matcher = matcher;
        _logger = logger;
        try { _config = new RootedFileStore(storage.ConfigRoot); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Runtime route persistence is unavailable.");
        }
        // RuntimeRouteTicker refreshes bindings after its queued source-change
        // wakeup. A synchronous handler here would re-enter the source registry
        // while a connect/disconnect operation holds its non-reentrant gate.
    }

    public event Action? Changed;

    // Published route arrays are immutable inside the registry; the public API
    // still receives defensive copies. The scheduler can reuse this snapshot.
    internal RuntimeSourceRouteDefinition[] Current => Volatile.Read(ref _routes);

    public IReadOnlyList<RuntimeSourceRouteResponse> List()
    {
        _gate.Wait();
        try { return ToResponses(_routes); }
        finally { _gate.Release(); }
    }

    internal async Task<bool> RefreshScriptBindingsAsync(CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref _routes);
        if (current.Length == 0)
            return false;

        var changed = false;
        foreach (var route in current)
        {
            if (route.ScriptMatchMode is not ("exact" or "fuzzy")) continue;
            var path = _sources.GetClock(route.SourceId)?.State.Path;
            var matched = string.IsNullOrWhiteSpace(path) ? null
                : _matcher.Match(path, fuzzy: route.ScriptMatchMode == "fuzzy");
            if (!string.Equals(route.ScriptId, matched, StringComparison.OrdinalIgnoreCase))
            {
                changed = true;
                break;
            }
        }

        if (!changed) return false;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var freshChanged = false;
            var fresh = _routes.Select(route =>
            {
                if (route.ScriptMatchMode is not ("exact" or "fuzzy"))
                    return route;

                var mediaPath = _sources.GetClock(route.SourceId)?.State.Path;
                var matchedScriptId = string.IsNullOrWhiteSpace(mediaPath)
                    ? null
                    : _matcher.Match(mediaPath, fuzzy: route.ScriptMatchMode == "fuzzy");

                if (!string.Equals(route.ScriptId, matchedScriptId, StringComparison.OrdinalIgnoreCase))
                {
                    freshChanged = true;
                    return route with { ScriptId = matchedScriptId };
                }
                return route;
            }).ToArray();

            if (!freshChanged)
                return false;

            await PublishRoutesLockedAsync(fresh).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke();
        return true;
    }

    public RuntimeSourceRouteDefinition[] Snapshot()
    {
        _gate.Wait();
        try { return _routes.Select(Clone).ToArray(); }
        finally { _gate.Release(); }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        RuntimeSourceRouteDefinition[] loaded;
        if (_config is null)
            return;
        try
        {
            loaded = await _config.ReadJsonAsync<RuntimeSourceRouteDefinition[]>(StoreFile,
                cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (FileNotFoundException)
        {
            loaded = [];
        }
        catch (JsonException exception)
        {
            _logger.LogError(exception, "Ignoring malformed runtime route configuration.");
            loaded = [];
        }

        var normalized = ResolveScriptBindings(Normalize(loaded)).Select(route =>
        {
            if (route.ScriptId is null || _scripts.Contains(route.ScriptId))
                return route;
            _logger.LogWarning("Runtime route for {SourceId} references missing script {ScriptId}; leaving it unmatched.",
                route.SourceId, route.ScriptId);
            return route with { ScriptId = null, DetachedScriptAxes = null };
        }).ToArray();
        var validation = Validate(normalized);
        if (validation is not null)
        {
            _logger.LogWarning("Ignoring runtime route configuration: {Reason}", validation);
            normalized = [];
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await PublishRoutesLockedAsync(normalized).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<RuntimeRoutingOperation> SetAsync(IEnumerable<RuntimeSourceRouteDefinition> routes,
        CancellationToken cancellationToken = default)
    {
        var normalized = ResolveScriptBindings(Normalize(routes));
        var validation = Validate(normalized);
        if (validation is not null)
            return new(RuntimeRoutingOperationStatus.Invalid, Error: validation);
        if (_config is null)
            return new(RuntimeRoutingOperationStatus.Unavailable,
                Error: "The configured root is not writable.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _config.WriteJsonAsync(StoreFile, normalized, cancellationToken).ConfigureAwait(false);
            await PublishRoutesLockedAsync(normalized).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(RuntimeRoutingOperationStatus.Unavailable, Error: exception.Message);
        }
        finally
        {
            _gate.Release();
        }
        Changed?.Invoke();
        return new(RuntimeRoutingOperationStatus.Success, List());
    }

    public async Task<RouteNavigationResult> NavigateAsync(string sourceId, ScriptNavigationSelection selection,
        RuntimeScriptEvaluator evaluator, HeadlessPlayerEngine engine, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var route = _routes.FirstOrDefault(r => r.SourceId.Equals(sourceId, StringComparison.OrdinalIgnoreCase));
            if (route is null)
                return new(RouteNavigationStatus.Missing, "No runtime route exists for this source.");
            if (route.ScriptId is null)
                return new(RouteNavigationStatus.Conflict, "Navigation requires a named script bound to this route.");

            var internalSource = _sources.IsConnectedInternal(sourceId);
            var external = internalSource ? null : _sources.GetClock(sourceId);
            double position, duration;
            if (internalSource)
            {
                var clock = engine.GetClockSample();
                if (clock.State == PlayerState.Empty)
                    return new(RouteNavigationStatus.Conflict, "The internal media clock is not loaded.");
                position = clock.Position.TotalSeconds;
                duration = engine.Duration.TotalSeconds;
            }
            else
            {
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (external is not { Connected: true, HasActiveMedia: true } || external.IsStaleAt(now))
                    return new(RouteNavigationStatus.Conflict, "A fresh media clock is required for navigation.");
                if (route.ScriptMatchMode is "exact" or "fuzzy"
                    && (string.IsNullOrWhiteSpace(external.State.Path) || !route.ScriptId.Equals(
                        _matcher.Match(external.State.Path, route.ScriptMatchMode == "fuzzy"), StringComparison.OrdinalIgnoreCase)))
                    return new(RouteNavigationStatus.Conflict, "The current media no longer matches the bound script.");
                duration = external.State.DurationSeconds;
                position = external.State.PositionSeconds;
                if (external.State.Playing && external.MonotonicTimestamp > 0)
                    position += Math.Max(0, System.Diagnostics.Stopwatch.GetElapsedTime(external.MonotonicTimestamp, now).TotalSeconds)
                        * Math.Clamp(external.State.PlaybackSpeed, .25, 4);
            }
            if (!double.IsFinite(duration) || duration <= 0 || duration >= TimeSpan.MaxValue.TotalSeconds
                || !double.IsFinite(position))
                return new(RouteNavigationStatus.Conflict, "The source does not expose a usable media timeline.");
            if (!evaluator.TryGetResources(route.ScriptId, out var tracks))
                return new(RouteNavigationStatus.Conflict, "The bound script could not be read.");
            var destination = ScriptNavigation.Resolve(selection, Math.Clamp(position, 0, duration), duration,
                tracks, engine.AxisConfigurations, route.DetachedScriptAxes);
            if (destination is null)
                return new(RouteNavigationStatus.Missing, "The bound script has no destination for this request.");
            cancellationToken.ThrowIfCancellationRequested();
            var target = TimeSpan.FromSeconds(destination.Value);
            if (internalSource)
                engine.Seek(target);
            else
            {
                var moved = await _sources.SeekFromNavigationAsync(sourceId, target, external!, cancellationToken)
                    .ConfigureAwait(false);
                if (moved.Status != MediaSourceOperationStatus.Success)
                    return new(moved.Status == MediaSourceOperationStatus.Invalid ? RouteNavigationStatus.Conflict
                        : RouteNavigationStatus.Rejected, "The selected source could not confirm the navigation seek.");
            }
            return new(RouteNavigationStatus.Success, ScriptId: route.ScriptId, PositionSeconds: destination);
        }
        finally { _gate.Release(); }
    }

    public async Task<RouteSegmentLoopResult> SegmentAsync(string sourceId, RouteSegmentLoopRequest? request,
        bool clear, RuntimeScriptEvaluator evaluator, HeadlessPlayerEngine engine, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var route = _routes.FirstOrDefault(r => r.SourceId.Equals(sourceId, StringComparison.OrdinalIgnoreCase));
            if (route is null)
                return new(RouteNavigationStatus.Missing, Error: "No runtime route exists for this source.");
            if (!string.Equals(_sources.GetKind(sourceId), "internal", StringComparison.OrdinalIgnoreCase))
                return ExternalSegmentLocked(route, request, clear, evaluator, engine, cancellationToken);
            if (!_sources.IsConnectedInternal(sourceId))
                return new(RouteNavigationStatus.Conflict, Error: "This operation requires a connected Internal clock.");
            if (_internalSegment is not null && engine.GetSegmentLoop() is null)
                Volatile.Write(ref _internalSegment, null);
            var owned = _internalSegment?.Route.SourceId.Equals(sourceId, StringComparison.OrdinalIgnoreCase) is true;
            if (_internalSegment is not null && !owned && (request is not null || clear))
                return new(RouteNavigationStatus.Conflict, Error: "A different route owns the shared Internal clock segment.");
            if (clear && owned)
            {
                ClearInternalSegmentLocked();
                Changed?.Invoke();
            }
            if (request is not null)
            {
                if (route.ScriptId is null && route.ScriptMatchMode != "global")
                    return new(RouteNavigationStatus.Conflict, Error: "No script is bound to this route.");
                if (_routes.Any(r => _sources.IsConnectedInternal(r.SourceId) && _outputs.GetConnectedRoute(r).Polled))
                    return new(RouteNavigationStatus.Conflict, Error: "Internal segments require fixed, not keyframe-polled, output.");
                var start = request.StartSeconds;
                var end = request.EndSeconds;
                if (request.CurrentChapter)
                {
                    if (route.ScriptId is null || !evaluator.TryGetResources(route.ScriptId, out var tracks))
                        return new(RouteNavigationStatus.Conflict, Error: "The current chapter requires a named script.");
                    var chapter = ScriptNavigation.FindCurrentChapter(engine.GetClockSample().Position.TotalSeconds,
                        tracks, engine.AxisConfigurations, route.DetachedScriptAxes);
                    if (chapter is null)
                        return new(RouteNavigationStatus.Missing, Error: "No chapter intersects the current position.");
                    (start, end) = (chapter.StartPosition, chapter.EndPosition);
                }
                if (start is not { } a || end is not { } b || !engine.TrySetSegmentLoop(a, b))
                    return new(RouteNavigationStatus.Conflict, Error: "The segment must fit a loaded Internal timeline.");
                Volatile.Write(ref _internalSegment, new InternalSegmentBinding(route, engine));
                foreach (var internalRoute in _routes.Where(r => _sources.IsConnectedInternal(r.SourceId)))
                    _outputs.InvalidateRoutedTimeline(internalRoute);
                return new(RouteNavigationStatus.Success, a, b, OwnerSourceId: route.SourceId);
            }
            return _internalSegment is { } binding && engine.GetSegmentLoop() is { } segment
                ? new(RouteNavigationStatus.Success, segment.StartSeconds, segment.EndSeconds, OwnerSourceId: binding.Route.SourceId)
                : new(RouteNavigationStatus.Success);
        }
        finally { _gate.Release(); }
    }

    private RouteSegmentLoopResult ExternalSegmentLocked(RuntimeSourceRouteDefinition route, RouteSegmentLoopRequest? request,
        bool clear, RuntimeScriptEvaluator evaluator, HeadlessPlayerEngine engine, CancellationToken cancellationToken)
    {
        _externalSegments.TryGetValue(route.SourceId, out var existing);
        if (clear)
        {
            if (_externalSegments.TryRemove(route.SourceId, out var removed))
            {
                removed.Cancel();
                _outputs.InvalidateRoutedTimeline(route);
                Changed?.Invoke();
            }
            return new(RouteNavigationStatus.Success);
        }
        if (request is null)
            return existing is null ? new(RouteNavigationStatus.Success) : DescribeExternalSegment(existing);
        if (existing?.HasDispatch is true)
            return new(RouteNavigationStatus.Conflict, Error: "The previous segment seek is still being sent.");
        var output = _outputs.GetConnectedRoute(route);
        if (route.ScriptId is null || !output.Connected || output.Polled)
            return new(RouteNavigationStatus.Conflict, Error: "External segments require a named script and a connected fixed output.");
        var clock = _sources.GetClock(route.SourceId);
        if (clock is not { Connected: true, HasActiveMedia: true, SupportsObservedSeek: true, Observation: { State: var observed } }
            || clock.IsStaleAt(System.Diagnostics.Stopwatch.GetTimestamp()))
            return new(RouteNavigationStatus.Conflict, Error: "A fresh seek-observable Emby or Jellyfin timeline is required.");
        if (route.ScriptMatchMode is "exact" or "fuzzy"
            && (string.IsNullOrWhiteSpace(observed.Path) || !route.ScriptId.Equals(
                _matcher.Match(observed.Path, route.ScriptMatchMode == "fuzzy"), StringComparison.OrdinalIgnoreCase)))
            return new(RouteNavigationStatus.Conflict, Error: "The current media no longer matches the bound script.");
        var start = request.StartSeconds;
        var end = request.EndSeconds;
        if (request.CurrentChapter)
        {
            if (!evaluator.TryGetResources(route.ScriptId, out var tracks))
                return new(RouteNavigationStatus.Conflict, Error: "The bound script could not be read.");
            var chapter = ScriptNavigation.FindCurrentChapter(observed.Position.TotalSeconds, tracks,
                engine.AxisConfigurations, route.DetachedScriptAxes);
            if (chapter is null)
                return new(RouteNavigationStatus.Missing, Error: "No chapter intersects the current position.");
            (start, end) = (chapter.StartPosition, chapter.EndPosition);
        }
        if (start is not { } a || end is not { } b || !double.IsFinite(a) || !double.IsFinite(b) || a < 0
            || b <= a || b > observed.Duration.TotalSeconds || TimeSpan.FromSeconds(a) >= TimeSpan.FromSeconds(b))
            return new(RouteNavigationStatus.Conflict, Error: "The segment must fit the observed remote timeline.");
        cancellationToken.ThrowIfCancellationRequested();
        var binding = new ExternalSegmentBinding(route, _sources, a, b, clock, Interlocked.Increment(ref _externalSegmentGeneration));
        existing?.Cancel();
        _externalSegments[route.SourceId] = binding;
        _outputs.InvalidateRoutedTimeline(route);
        binding.Start(clock);
        Changed?.Invoke();
        return DescribeExternalSegment(binding);
    }

    private static RouteSegmentLoopResult DescribeExternalSegment(ExternalSegmentBinding binding)
        => new(RouteNavigationStatus.Success, binding.StartSeconds, binding.EndSeconds,
            OwnerSourceId: binding.Owner.SourceId, Phase: binding.Phase switch
            {
                ExternalSegmentPhase.Dispatching => "dispatching",
                ExternalSegmentPhase.AwaitingObservation => "awaiting-observation",
                ExternalSegmentPhase.Running => "running",
                ExternalSegmentPhase.Faulted => "faulted",
                _ => "retired"
            });

    internal ExternalSegmentBinding? GetExternalSegment(string sourceId) => _externalSegments.GetValueOrDefault(sourceId);

    internal void ReleaseConfirmedExternalSegment(RuntimeSourceRouteDefinition route, ExternalSegmentBinding segment)
    {
        if (!_externalSegments.TryRemove(new KeyValuePair<string, ExternalSegmentBinding>(route.SourceId, segment))) return;
        segment.Cancel();
        _outputs.InvalidateRoutedTimeline(route);
        Changed?.Invoke();
    }

    internal async Task ReconcileInternalSegmentAsync(CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref _internalSegment);
        if (current is null || _sources.IsConnectedInternal(current.Route.SourceId)) return;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(current, _internalSegment) && !_sources.IsConnectedInternal(current.Route.SourceId))
                ClearInternalSegmentLocked();
        }
        finally { _gate.Release(); }
    }

    private void ClearInternalSegmentLocked()
    {
        _internalSegment?.Engine.ClearSegmentLoop();
        Volatile.Write(ref _internalSegment, null);
    }

    public async Task RemoveSourceAsync(string sourceId, CancellationToken cancellationToken = default)
        => await RemoveAsync(route => route.SourceId.Equals(sourceId, StringComparison.OrdinalIgnoreCase),
            cancellationToken).ConfigureAwait(false);

    public async Task RemoveOutputAsync(string outputId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        RuntimeSourceRouteDefinition[] next;
        try
        {
            next = _routes.Select(route => route with
                {
                    OutputIds = route.OutputIds.Where(id => !id.Equals(outputId,
                        StringComparison.OrdinalIgnoreCase)).ToArray()
                })
                .Where(route => route.OutputIds.Length > 0).ToArray();
        }
        finally
        {
            _gate.Release();
        }
        await SetAsync(next, cancellationToken).ConfigureAwait(false);
    }

    private async Task RemoveAsync(Func<RuntimeSourceRouteDefinition, bool> predicate,
        CancellationToken cancellationToken)
    {
        RuntimeSourceRouteDefinition[] next;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { next = _routes.Where(route => !predicate(route)).Select(Clone).ToArray(); }
        finally { _gate.Release(); }
        await SetAsync(next, cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishRoutesLockedAsync(RuntimeSourceRouteDefinition[] routes)
    {
        // Once persistence succeeds, commit both runtime views even if the HTTP caller disconnects.
        // Updating output ownership first rejects any in-flight frame from a replaced route.
        await _outputs.SetRuntimeRoutedOutputsAsync(routes).ConfigureAwait(false);
        bool SameBinding(RuntimeSourceRouteDefinition first, RuntimeSourceRouteDefinition other)
            => first.SourceId.Equals(other.SourceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(first.ScriptId, other.ScriptId, StringComparison.OrdinalIgnoreCase)
                && first.ScriptMatchMode == other.ScriptMatchMode
                && (first.DetachedScriptAxes ?? []).SequenceEqual(other.DetachedScriptAxes ?? [], StringComparer.OrdinalIgnoreCase);
        if (_internalSegment is { Route: var owner } && !routes.Any(route => SameBinding(owner, route)))
            ClearInternalSegmentLocked();
        foreach (var (source, binding) in _externalSegments)
            if (!routes.Any(route => SameBinding(binding.Owner, route)) && _externalSegments.TryRemove(source, out var removed))
                removed.Cancel();
        Volatile.Write(ref _routes, routes);
    }

    private string? Validate(RuntimeSourceRouteDefinition[] routes)
    {
        if (routes.Length > 128 || routes.Sum(route => route.OutputIds.Length) > 512)
            return "runtime routing supports at most 128 sources and 512 connections.";
        var assignedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in routes)
        {
            if (!_sources.Contains(route.SourceId))
                return $"media source '{route.SourceId}' does not exist.";
            if (route.ScriptMatchMode is not ("exact" or "fuzzy" or "manual" or "global"))
                return $"script match mode '{route.ScriptMatchMode}' is not supported.";
            if (route.ScriptId is not null && !_scripts.Contains(route.ScriptId))
                return $"script '{route.ScriptId}' does not exist.";
            if (route.DetachedScriptAxes is { Length: > 0 } detached)
            {
                if (route.ScriptMatchMode != "manual" || route.ScriptId is null)
                    return "Detached script axes require a named manual script binding.";
                if (detached.Any(name => !DeviceAxis.All.Any(axis => axis.Name == name)))
                    return "Detached script axes must use standard axis names.";
            }
            foreach (var outputId in route.OutputIds)
            {
                if (!_outputs.Contains(outputId))
                    return $"output target '{outputId}' does not exist.";
                if (!assignedOutputs.Add(outputId))
                    return $"output target '{outputId}' cannot be assigned to more than one source.";
            }
        }
        return null;
    }

    private static RuntimeSourceRouteDefinition[] Normalize(IEnumerable<RuntimeSourceRouteDefinition> routes)
        => routes.Where(route => !string.IsNullOrWhiteSpace(route.SourceId))
            .GroupBy(route => route.SourceId.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => new RuntimeSourceRouteDefinition(group.Key,
                group.SelectMany(route => route.OutputIds ?? [])
                    .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                group.Any(route => route.LoopEnabled),
                group.Select(route => route.ScriptId?.Trim())
                    .FirstOrDefault(scriptId => !string.IsNullOrWhiteSpace(scriptId)),
                group.Select(route => (route.ScriptMatchMode ?? "global").Trim().ToLowerInvariant()).First(),
                group.First().SyncOnScriptResourceChanged,
                group.First().DetachedScriptAxes is { Length: > 0 } axes
                    ? axes.Select(axis => (axis ?? string.Empty).Trim().ToUpperInvariant())
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() : null))
            .Where(route => route.OutputIds.Length > 0)
            .OrderBy(route => route.SourceId, StringComparer.OrdinalIgnoreCase).ToArray();

    private static RuntimeSourceRouteDefinition Clone(RuntimeSourceRouteDefinition route)
        => route with { OutputIds = [.. route.OutputIds], DetachedScriptAxes = route.DetachedScriptAxes?.ToArray() };

    private RuntimeSourceRouteDefinition[] ResolveScriptBindings(
        IEnumerable<RuntimeSourceRouteDefinition> routes)
        => routes.Select(route =>
        {
            if (route.ScriptMatchMode == "global")
                return route with { ScriptId = null };
            if (route.ScriptMatchMode == "manual")
                return route;
            if (route.ScriptMatchMode is not ("exact" or "fuzzy"))
                return route;

            var mediaPath = _sources.GetClock(route.SourceId)?.State.Path;
            if (string.IsNullOrWhiteSpace(mediaPath))
                return route;
            return route with
            {
                ScriptId = _matcher.Match(mediaPath, fuzzy: route.ScriptMatchMode == "fuzzy")
            };
        }).ToArray();

    private static IReadOnlyList<RuntimeSourceRouteResponse> ToResponses(
        IEnumerable<RuntimeSourceRouteDefinition> routes)
        => routes.Select(route => new RuntimeSourceRouteResponse(route.SourceId,
            [.. route.OutputIds], route.LoopEnabled, route.ScriptId,
            route.ScriptMatchMode, route.SyncOnScriptResourceChanged, route.DetachedScriptAxes?.ToArray())).ToArray();

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            foreach (var state in _externalSegments.Values) state.Cancel();
            _gate.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}

public sealed class RuntimeRouteTicker : BackgroundService
{
    private readonly RuntimeRoutingRegistry _routes;
    private readonly MediaSourceRegistry _sources;
    private readonly OutputTargetRegistry _outputs;
    private readonly HeadlessPlayerEngine _engine;
    private readonly RuntimeScriptEvaluator _scriptEvaluator;
    private readonly ILogger<RuntimeRouteTicker> _logger;
    private readonly TimeSpan _interval;
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private RuntimeSourceRouteDefinition[]? _lastRoutes;
    private bool _internalLoopEnabled;
    private readonly HashSet<string> _loopTriggered = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeExternalRoutes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RoutePlaybackSession> _playback = new(StringComparer.OrdinalIgnoreCase);
    private readonly long _startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

    public RuntimeRouteTicker(RuntimeRoutingRegistry routes, MediaSourceRegistry sources,
        OutputTargetRegistry outputs, HeadlessPlayerEngine engine,
        RuntimeScriptEvaluator scriptEvaluator, IConfiguration configuration,
        ILogger<RuntimeRouteTicker> logger)
    {
        _routes = routes;
        _sources = sources;
        _outputs = outputs;
        _engine = engine;
        _scriptEvaluator = scriptEvaluator;
        _logger = logger;
        _interval = TimeSpan.FromSeconds(1d / ServerOptions.ResolveTickHz(configuration));
        _routes.Changed += Wake;
        _sources.Changed += Wake;
        _outputs.Changed += Wake;
        _scriptEvaluator.Changed += Wake;
        _engine.SnapshotChanged += OnEngineChanged;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        PeriodicTimer? timer = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                while (_wake.Reader.TryRead(out _)) { }
                var playing = false;
                try { playing = await TickAsync(stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception) { _logger.LogError(exception, "Runtime route tick failed."); }
                if (playing)
                {
                    timer ??= new PeriodicTimer(_interval);
                    await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    timer?.Dispose();
                    timer = null;
                    // Keep changes queued during TickAsync so an idle route
                    // cannot miss the only notification for a new media path.
                    await _wake.Reader.ReadAsync(stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { timer?.Dispose(); }
    }

    private void Wake() => _wake.Writer.TryWrite(true);

    private void OnEngineChanged(object? sender, EngineSnapshot snapshot)
    {
        if (_routes.Current.Length > 0) Wake();
    }

    public override void Dispose()
    {
        _routes.Changed -= Wake;
        _sources.Changed -= Wake;
        _outputs.Changed -= Wake;
        _scriptEvaluator.Changed -= Wake;
        _engine.SnapshotChanged -= OnEngineChanged;
        if (_internalLoopEnabled)
            _engine.SetLoopAtEnd(false);
        base.Dispose();
    }

    private async Task<bool> TickAsync(CancellationToken cancellationToken)
    {
        await _routes.RefreshScriptBindingsAsync(cancellationToken).ConfigureAwait(false);
        await _routes.ReconcileInternalSegmentAsync(cancellationToken).ConfigureAwait(false);
        var routes = _routes.Current;
        if (!ReferenceEquals(routes, _lastRoutes))
        {
            _scriptEvaluator.RetainScripts(routes.Where(route => route.ScriptId is not null)
                .Select(route => route.ScriptId!).ToHashSet(StringComparer.OrdinalIgnoreCase));
            _loopTriggered.Clear();
            var live = routes.Select(route => route.SourceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _activeExternalRoutes.IntersectWith(live);
            foreach (var stale in _playback.Keys.Where(id => !live.Contains(id)).ToArray())
                _playback.Remove(stale);
            _lastRoutes = routes;
        }
        // Internal routes share one engine clock. Apply the loop policy once
        // centrally so no route can race another route or a user Stop/Pause.
        var loopInternal = false;
        foreach (var route in routes)
        {
            if (!route.LoopEnabled || (route.ScriptId is null && route.ScriptMatchMode != "global")
                || !_sources.IsConnectedInternal(route.SourceId) || !_outputs.GetConnectedRoute(route).Connected)
                continue;
            loopInternal = true;
            break;
        }
        if (loopInternal != _internalLoopEnabled)
        {
            _internalLoopEnabled = loopInternal;
            _engine.SetLoopAtEnd(loopInternal);
        }
        if (routes.Length == 0) return false;
        var playing = false;
        var axisConfigurations = _engine.AxisConfigurations;
        var tickTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var tickTime = System.Diagnostics.Stopwatch.GetElapsedTime(_startedTimestamp, tickTimestamp);
        foreach (var route in routes)
        {
            var (connected, polled) = _outputs.GetConnectedRoute(route);
            if (!connected)
            {
                _playback.Remove(route.SourceId);
                continue;
            }
            var internalSource = _sources.GetKind(route.SourceId)?.Equals("internal",
                StringComparison.OrdinalIgnoreCase) == true;
            MediaClockResponse? state = null;
            var routePlaying = false;
            var bounded = false;
            long segmentRevision = 0;
            PlayerState internalState = PlayerState.Empty;
            ExternalSegmentBinding? externalSegment = null;
            long seekRevision;
            TimeSpan position;
            var engineSnapshot = _engine.Current;
            if (internalSource)
            {
                if (!_sources.IsConnectedInternal(route.SourceId))
                {
                    if (_playback.Remove(route.SourceId))
                        _outputs.InvalidateRoutedTimeline(route, polledOnly: true);
                    continue;
                }
                // The ticker for global state and this route ticker have independent
                // phases. A routed script must sample the clock, not the previous tick.
                var clock = _engine.GetRoutedClockSample();
                position = clock.Position;
                routePlaying = clock.State == PlayerState.Playing;
                seekRevision = clock.SeekRevision;
                segmentRevision = clock.SegmentRevision;
                internalState = clock.State;
                bounded = clock.SegmentActive;
                if (!clock.OutputAllowed)
                {
                    playing |= routePlaying;
                    continue;
                }
            }
            else
            {
                externalSegment = _routes.GetExternalSegment(route.SourceId);
                var sample = _sources.GetClock(route.SourceId);
                if (sample is not { Connected: true, HasActiveMedia: true } || sample.IsStaleAt(tickTimestamp))
                {
                    if (externalSegment is not null)
                        playing |= externalSegment.Step(sample, TimeSpan.Zero, tickTimestamp).Awaiting;
                    _playback.Remove(route.SourceId);
                    _loopTriggered.Remove(route.SourceId);
                    if (_activeExternalRoutes.Remove(route.SourceId))
                        _outputs.InvalidateRoutedTimeline(route);
                    continue;
                }
                state = sample.State;
                seekRevision = sample.SeekRevision;
                var positionStamp = sample.MonotonicTimestamp;
                if (externalSegment is not null && sample.Observation is { State: var observation })
                {
                    // Neither an optimistic pause/resume nor a local seek may
                    // fabricate progress or contribute to post-seek admission.
                    state = state with { PositionSeconds = observation.Position.TotalSeconds,
                        Playing = state.Playing && observation.Playing, PlaybackSpeed = observation.PlaybackSpeed };
                    positionStamp = sample.LastSuccessfulPollTimestamp;
                }
                position = TimeSpan.FromSeconds(Math.Max(0, state.PositionSeconds));
                if (state.Playing)
                {
                    routePlaying = true;
                    var elapsed = positionStamp == 0
                        ? DateTimeOffset.UtcNow - sample.UpdatedAtUtc
                        : System.Diagnostics.Stopwatch.GetElapsedTime(positionStamp, tickTimestamp);
                    position += TimeSpan.FromSeconds(Math.Max(0, elapsed.TotalSeconds) *
                        Math.Clamp(state.PlaybackSpeed, 0.25, 4));
                }
                if (state.DurationSeconds > 0)
                    position = TimeSpan.FromSeconds(Math.Min(position.TotalSeconds, state.DurationSeconds));
                if (externalSegment is not null)
                {
                    bounded = true;
                    segmentRevision = -externalSegment.Generation;
                    _loopTriggered.Remove(route.SourceId);
                    var step = externalSegment.Step(sample, position, tickTimestamp);
                    if (step.Release)
                    {
                        _activeExternalRoutes.Remove(route.SourceId);
                        _playback.Remove(route.SourceId);
                        _routes.ReleaseConfirmedExternalSegment(route, externalSegment);
                        continue;
                    }
                    playing |= step.Awaiting || (routePlaying && externalSegment.Phase == ExternalSegmentPhase.Running);
                    if (!step.Publish)
                    {
                        if (_activeExternalRoutes.Remove(route.SourceId)) _outputs.InvalidateRoutedTimeline(route);
                        continue;
                    }
                }
            }

            OutputFrame frame;
            if (route.ScriptId is not null)
            {
                if (!_scriptEvaluator.TryGetTracks(route.ScriptId, out var tracks))
                {
                    if (_playback.Remove(route.SourceId))
                        _outputs.InvalidateRoutedTimeline(route, polledOnly: true);
                    continue;
                }
                if (!_playback.TryGetValue(route.SourceId, out var session))
                    _playback[route.SourceId] = session = new RoutePlaybackSession();
                var syncOnScriptChange = route.SyncOnScriptResourceChanged ?? true;
                if (session.Sync.SyncOnScriptResourceChanged != syncOnScriptChange)
                    session.Sync = session.Sync with { SyncOnScriptResourceChanged = syncOnScriptChange };
                session.SetSegmentRevision(segmentRevision);
                session.CapturePolledAxisEvents = polled && !bounded;
                session.DetachedScriptAxes = route.DetachedScriptAxes;
                session.MediaResourceIdentity = state?.Path;
                frame = session.Step(route.ScriptId, position, tickTime, routePlaying,
                    state?.PlaybackSpeed ?? 1, tracks, axisConfigurations, seekRevision);
                // A paused clock can still have an active sync, return-home
                // transition or explicitly enabled paused motion.
                playing |= session.NeedsTicks;
            }
            else if (route.ScriptMatchMode == "global")
            {
                _playback.Remove(route.SourceId);
                if (engineSnapshot.ScriptName is null)
                    continue;
                frame = _engine.Evaluate(position);
            }
            else
            {
                _playback.Remove(route.SourceId);
                continue;
            }
            playing |= routePlaying;
            if (internalSource && !_engine.CanPublishRoutedClockSample(position, internalState, seekRevision, segmentRevision, bounded))
                continue;
            if (!internalSource && !ReferenceEquals(externalSegment, _routes.GetExternalSegment(route.SourceId)))
                continue;
            if (externalSegment is not null && (_sources.GetClock(route.SourceId) is not { } liveSample
                || !externalSegment.IsCurrentSample(liveSample, seekRevision)
                || liveSample.IsStaleAt(System.Diagnostics.Stopwatch.GetTimestamp())))
                continue;
            foreach (var outputId in route.OutputIds)
                if (_outputs.PublishRouted(route, outputId, frame) && !internalSource)
                    _activeExternalRoutes.Add(route.SourceId);

            if (state is null || externalSegment is not null || !route.LoopEnabled || !state.Playing || state.DurationSeconds <= 0)
            {
                _loopTriggered.Remove(route.SourceId);
                continue;
            }
            // Leave a positive low band for rearming even for sub-second
            // clips, and avoid a pre-roll larger than half a very short clip.
            var loopThreshold = state.DurationSeconds - Math.Min(0.35, state.DurationSeconds * 0.5);
            var rearmThreshold = Math.Min(loopThreshold * 0.5, 0.65);
            if (position.TotalSeconds >= loopThreshold && _loopTriggered.Add(route.SourceId))
                await _sources.SeekAsync(route.SourceId, TimeSpan.Zero, cancellationToken)
                    .ConfigureAwait(false);
            else if (position.TotalSeconds < rearmThreshold)
                _loopTriggered.Remove(route.SourceId);
        }
        return playing;
    }
}
