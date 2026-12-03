using System.Text.Json;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Storage;

namespace MultiFunPlayer.Server;

public sealed record DeviceAxisResponse(
    string Axis,
    double Minimum,
    double Maximum,
    bool Inverted,
    string Interpolation,
    bool LimitEnabled,
    double LimitMinimum,
    double LimitMaximum,
    double? MaximumTravel,
    bool AutoHomeEnabled = false,
    double AutoHomeDelay = 5,
    double AutoHomeDuration = 3,
    double? AutoHomeTarget = null,
    bool ScriptInvert = false,
    double ScriptScale = 1,
    double TimeOffsetSeconds = 0,
    bool SpeedLimitEnabled = false,
    double SpeedLimitUnitsPerSecond = 10,
    string? LinkAxis = null,
    string? MotionProvider = null,
    bool? MotionProviderWithoutScript = null,
    string? MotionProviderWithAxis = null,
    long? MotionSeed = null,
    string? MotionPattern = null,
    double? MotionCurveDuration = null,
    bool? MotionCurveLooping = null,
    bool? MotionCurveSyncOnEnd = null,
    string? MotionCurveInterpolation = null,
    IReadOnlyList<MotionCurvePoint>? MotionCurvePoints = null,
    IReadOnlyList<MotionKeyframe>? MotionLoopKeyframes = null,
    string? MotionLoopInterpolation = null,
    bool? LinkHasPriority = null,
    string? SmartLimitInputAxis = null,
    string? SmartLimitMode = null,
    double? SmartLimitTarget = null,
    IReadOnlyList<SmartLimitPoint>? SmartLimitPoints = null,
    bool? AutoHomeInsideScript = null);

public sealed record DeviceAxisRequest(
    string? Axis,
    double Minimum = 0,
    double Maximum = 1,
    bool Inverted = false,
    string Interpolation = "Linear",
    bool LimitEnabled = false,
    double LimitMinimum = 0,
    double LimitMaximum = 1,
    double? MaximumTravel = null,
    bool? AutoHomeEnabled = null,
    double? AutoHomeDelay = null,
    double? AutoHomeDuration = null,
    double? AutoHomeTarget = null,
    bool? ScriptInvert = null,
    double? ScriptScale = null,
    double? TimeOffsetSeconds = null,
    bool? SpeedLimitEnabled = null,
    double? SpeedLimitUnitsPerSecond = null,
    string? LinkAxis = null,
    string? MotionProvider = null,
    bool? MotionProviderWithoutScript = null,
    string? MotionProviderWithAxis = null,
    long? MotionSeed = null,
    string? MotionPattern = null,
    double? MotionCurveDuration = null,
    bool? MotionCurveLooping = null,
    bool? MotionCurveSyncOnEnd = null,
    string? MotionCurveInterpolation = null,
    IReadOnlyList<MotionCurvePoint>? MotionCurvePoints = null,
    IReadOnlyList<MotionKeyframe>? MotionLoopKeyframes = null,
    string? MotionLoopInterpolation = null,
    bool? LinkHasPriority = null,
    string? SmartLimitInputAxis = null,
    string? SmartLimitMode = null,
    double? SmartLimitTarget = null,
    IReadOnlyList<SmartLimitPoint>? SmartLimitPoints = null,
    bool? AutoHomeInsideScript = null);

public sealed record DeviceAxesRequest(IReadOnlyList<DeviceAxisRequest>? Axes);

public enum DeviceAxisOperationStatus
{
    Success,
    Invalid,
    NotFound,
    Unavailable
}

public sealed record DeviceAxisOperation(
    DeviceAxisOperationStatus Status,
    DeviceAxisResponse? Axis = null,
    string? Error = null);

public sealed record DeviceAxesOperation(
    DeviceAxisOperationStatus Status,
    IReadOnlyList<DeviceAxisResponse>? Axes = null,
    string? Error = null);

/// <summary>
/// Persists and applies the portable per-axis output policy. This registry is
/// intentionally independent from ASP.NET DTOs so the engine remains usable
/// by a CLI, service, or another host.
/// </summary>
public sealed record MotionKeyframe(double Position, double Value);

public sealed class DeviceAxisRegistry : IHostedService, IAsyncDisposable
{
    private const string StoreFile = "device-axis-settings.json";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stopGate = new();
    private Task? _stopTask;
    private readonly Dictionary<string, AxisConfiguration> _axes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly RootedFileStore? _config;
    private readonly HeadlessPlayerEngine _engine;
    private readonly ILogger<DeviceAxisRegistry> _logger;
    private bool _started;
    private int _disposed;

    private readonly bool _desktopProfile;

    public DeviceAxisRegistry(StorageOptions storage, HeadlessPlayerEngine engine,
        ILogger<DeviceAxisRegistry> logger, IConfiguration? configuration = null)
    {
        DeviceAxis.InitializeDefaults();
        _engine = engine;
        _logger = logger;
        var profile = configuration?["MFP_PLAYBACK_PROFILE"]
            ?? Environment.GetEnvironmentVariable("MFP_PLAYBACK_PROFILE");
        _desktopProfile = !string.Equals(profile, "portable", StringComparison.OrdinalIgnoreCase);
        foreach (var axis in DeviceAxis.All)
            _axes[axis.Name] = _desktopProfile
                ? AxisConfiguration.DesktopDefault(axis)
                : AxisConfiguration.Default(axis.Name);
        _engine.SetAxisConfigurations(_axes.Values);
        try
        {
            _config = new RootedFileStore(storage.ConfigRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Device axis settings persistence is unavailable.");
        }
    }

    public IReadOnlyList<DeviceAxisResponse> List()
    {
        _gate.Wait();
        try
        {
            return DeviceAxis.All.Select(axis => ToResponse(_axes[axis.Name])).ToArray();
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

            AxisSettingsDocument? document;
            try
            {
                document = await _config.ReadJsonAsync<AxisSettingsDocument>(StoreFile,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                document = null;
            }
            catch (JsonException exception)
            {
                _logger.LogWarning(exception, "Device axis settings are invalid; defaults will be used.");
                document = null;
            }

            if (document is null)
                return;
            if (document.SchemaVersion is not (1 or 2 or 3))
            {
                _logger.LogWarning("Ignoring unsupported device axis settings schema {SchemaVersion}.",
                    document.SchemaVersion);
                return;
            }

            foreach (var definition in document.Axes ?? [])
            {
                var previous = _axes.GetValueOrDefault(definition.Axis);
                if (TryConvert(definition, previous, document.SchemaVersion >= 2,
                        document.SchemaVersion >= 3, out var configuration, out var error))
                    _axes[configuration.Axis] = configuration;
                else
                    _logger.LogWarning("Ignoring invalid device axis setting: {Error}", error);
            }
            // Older servers accepted invalid graphs. Preserve all other
            // calibration while clearing the offending links before use.
            while (FindInvalidLink(_axes) is { } invalid)
            {
                _logger.LogWarning("Clearing invalid stored script link: {Error}", invalid.Error);
                var setting = _axes[invalid.Axis];
                _axes[invalid.Axis] = setting with { Playback = setting.Playback with { LinkAxis = null, LinkHasPriority = false } };
            }
            _engine.SetAxisConfigurations(_axes.Values);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // The host and DI disposal may both request shutdown. Share one flush
        // and never acquire a semaphore after it has been disposed.
        lock (_stopGate)
            return _stopTask ??= StopCoreAsync(cancellationToken);
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_config is not null && _started)
                await PersistLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DeviceAxisOperation> UpsertAsync(string axis, DeviceAxisRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(axis, request.Axis ?? axis, StringComparison.OrdinalIgnoreCase))
            return new(DeviceAxisOperationStatus.Invalid, Error: "The route axis must match the request axis.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var definition = FromRequest(axis, request);
            var previous = _axes.GetValueOrDefault(axis);
            if (!TryConvert(definition, previous, explicitPlayback: true, authoritativeMotion: false,
                    out var configuration, out var error))
                return new(DeviceAxisOperationStatus.Invalid, Error: error);
            if (_config is null)
                return new(DeviceAxisOperationStatus.Unavailable,
                    Error: "The configured root is not writable.");
            var updated = new Dictionary<string, AxisConfiguration>(_axes,
                StringComparer.OrdinalIgnoreCase)
            {
                [configuration.Axis] = configuration
            };
            if (FindInvalidLink(updated) is { } invalid)
                return new(DeviceAxisOperationStatus.Invalid, Error: invalid.Error);
            await PersistAsync(updated.Values, cancellationToken).ConfigureAwait(false);
            ReplaceLocked(updated.Values);
            return new(DeviceAxisOperationStatus.Success, ToResponse(configuration));
        }
        catch (IOException exception)
        {
            return new(DeviceAxisOperationStatus.Unavailable, Error: exception.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DeviceAxesOperation> ReplaceAsync(DeviceAxesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Axes is null)
            return new(DeviceAxisOperationStatus.Invalid, Error: "axes is required.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var configurations = new Dictionary<string, AxisConfiguration>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in request.Axes)
            {
                var definition = FromRequest(item.Axis ?? string.Empty, item);
                var previous = _axes.GetValueOrDefault(definition.Axis);
                if (!TryConvert(definition, previous, explicitPlayback: true, authoritativeMotion: false,
                        out var configuration, out var error))
                    return new(DeviceAxisOperationStatus.Invalid, Error: error);
                if (!configurations.TryAdd(configuration.Axis, configuration))
                    return new(DeviceAxisOperationStatus.Invalid,
                        Error: $"Axis '{configuration.Axis}' is duplicated.");
            }

            var missing = DeviceAxis.All.Where(axis => !configurations.ContainsKey(axis.Name))
                .Select(axis => axis.Name).ToArray();
            if (missing.Length > 0 || configurations.Count != DeviceAxis.All.Length)
            {
                return new(DeviceAxisOperationStatus.Invalid,
                    Error: $"The complete fixed axis set is required. Missing: {string.Join(", ", missing)}.");
            }
            if (FindInvalidLink(configurations) is { } invalid)
                return new(DeviceAxisOperationStatus.Invalid, Error: invalid.Error);
            if (_config is null)
                return new(DeviceAxisOperationStatus.Unavailable,
                    Error: "The configured root is not writable.");
            await PersistAsync(configurations.Values, cancellationToken).ConfigureAwait(false);
            ReplaceLocked(configurations.Values);
            return new(DeviceAxisOperationStatus.Success, ListLocked());
        }
        catch (IOException exception)
        {
            return new(DeviceAxisOperationStatus.Unavailable, Error: exception.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DeviceAxisOperation> DeleteAsync(string axis,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(axis))
            return new(DeviceAxisOperationStatus.Invalid, Error: "An axis name is required.");
        var standardAxis = DeviceAxis.All.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, axis, StringComparison.OrdinalIgnoreCase));
        if (standardAxis is null)
            return new(DeviceAxisOperationStatus.NotFound, Error: "Device axis setting not found.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_config is null)
                return new(DeviceAxisOperationStatus.Unavailable,
                    Error: "The configured root is not writable.");
            var updated = new Dictionary<string, AxisConfiguration>(_axes,
                StringComparer.OrdinalIgnoreCase)
            {
                [standardAxis.Name] = _desktopProfile
                    ? AxisConfiguration.DesktopDefault(standardAxis)
                    : AxisConfiguration.Default(standardAxis.Name)
            };
            await PersistAsync(updated.Values, cancellationToken).ConfigureAwait(false);
            ReplaceLocked(updated.Values);
            return new(DeviceAxisOperationStatus.Success);
        }
        catch (IOException exception)
        {
            return new(DeviceAxisOperationStatus.Unavailable, Error: exception.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task PersistLockedAsync(CancellationToken cancellationToken)
        => await PersistAsync(_axes.Values, cancellationToken).ConfigureAwait(false);

    private async Task PersistAsync(IEnumerable<AxisConfiguration> configurations,
        CancellationToken cancellationToken)
    {
        if (_config is null)
            throw new IOException("The configured root is not writable.");
        var document = new AxisSettingsDocument(3,
            DeviceAxis.All.Select(axis => configurations.First(configuration =>
                    string.Equals(configuration.Axis, axis.Name, StringComparison.OrdinalIgnoreCase)))
                .Select(ToDefinition).ToArray());
        await _config.WriteJsonAsync(StoreFile, document, cancellationToken).ConfigureAwait(false);
    }

    private IReadOnlyList<DeviceAxisResponse> ListLocked()
        => DeviceAxis.All.Select(axis => ToResponse(_axes[axis.Name])).ToArray();

    private void ReplaceLocked(IEnumerable<AxisConfiguration> configurations)
    {
        _axes.Clear();
        foreach (var configuration in configurations)
            _axes[configuration.Axis] = configuration;
        _engine.SetAxisConfigurations(_axes.Values);
    }

    private static (string Axis, string Error)? FindInvalidLink(IReadOnlyDictionary<string, AxisConfiguration> axes)
    {
        foreach (var axis in axes.Keys)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { axis };
            var current = axis;
            while (axes[current].Playback.LinkAxis is { Length: > 0 } target)
            {
                if (!axes.ContainsKey(target))
                    return (current, $"Axis '{current}' cannot link to unknown axis '{target}'.");
                if (!visited.Add(target))
                    return (current, $"Script link from '{current}' to '{target}' creates a circular axis link.");
                current = target;
            }
        }
        return null;
    }

    private static DeviceAxisDefinition FromRequest(string axis, DeviceAxisRequest request)
        => new(axis, request.Minimum, request.Maximum, request.Inverted, request.Interpolation,
            request.LimitEnabled, request.LimitMinimum, request.LimitMaximum, request.MaximumTravel,
            request.AutoHomeEnabled, request.AutoHomeDelay, request.AutoHomeDuration, request.AutoHomeTarget,
            request.ScriptInvert, request.ScriptScale, request.TimeOffsetSeconds, request.SpeedLimitEnabled,
            request.SpeedLimitUnitsPerSecond, request.LinkAxis, request.MotionProvider,
            request.MotionProviderWithoutScript, request.MotionProviderWithAxis, request.MotionSeed,
            request.MotionPattern, request.MotionCurveDuration, request.MotionCurveLooping,
            request.MotionCurveSyncOnEnd, request.MotionCurveInterpolation, request.MotionCurvePoints,
            request.MotionLoopKeyframes, request.MotionLoopInterpolation, request.LinkHasPriority,
            request.SmartLimitInputAxis, request.SmartLimitMode, request.SmartLimitTarget, request.SmartLimitPoints,
            request.AutoHomeInsideScript);

    private bool TryConvert(DeviceAxisDefinition definition, AxisConfiguration? previous, bool explicitPlayback,
        bool authoritativeMotion, out AxisConfiguration configuration, out string? error)
    {
        configuration = AxisConfiguration.Default(definition.Axis);
        error = null;
        var standardAxis = DeviceAxis.All.FirstOrDefault(axis =>
            string.Equals(axis.Name, definition.Axis, StringComparison.OrdinalIgnoreCase));
        if (standardAxis is null)
        {
            error = $"axis must be one of: {string.Join(", ", DeviceAxis.All.Select(axis => axis.Name))}.";
            return false;
        }
        if (!Enum.TryParse<InterpolationType>(definition.Interpolation, true, out var interpolation)
            || !Enum.IsDefined(interpolation))
        {
            error = "interpolation must be Linear, Pchip, Makima, or Step.";
            return false;
        }
        var desktop = _desktopProfile ? PlaybackAxisOptions.Desktop(standardAxis) : new PlaybackAxisOptions();
        var baseline = previous?.Playback ?? desktop;
        if (!explicitPlayback && previous is null)
            baseline = desktop;
        var smartAxis = definition.SmartLimitInputAxis is null ? baseline.SmartLimitInputAxis
            : MergeMotionText(definition.SmartLimitInputAxis, null, true)?.ToUpperInvariant();
        if (smartAxis is not null && !DeviceAxis.All.Any(axis => axis.Name == smartAxis))
        {
            error = $"Unknown smart limit input axis '{smartAxis}'.";
            return false;
        }
        var playback = baseline with
        {
            AutoHomeEnabled = definition.AutoHomeEnabled ?? baseline.AutoHomeEnabled,
            AutoHomeInsideScript = definition.AutoHomeInsideScript ?? baseline.AutoHomeInsideScript,
            AutoHomeDelay = definition.AutoHomeDelay ?? baseline.AutoHomeDelay,
            AutoHomeDuration = definition.AutoHomeDuration ?? baseline.AutoHomeDuration,
            AutoHomeTarget = definition.AutoHomeTarget ?? baseline.AutoHomeTarget,
            ScriptInvert = definition.ScriptInvert ?? baseline.ScriptInvert,
            ScriptScale = definition.ScriptScale ?? baseline.ScriptScale,
            TimeOffsetSeconds = definition.TimeOffsetSeconds ?? baseline.TimeOffsetSeconds,
            SpeedLimitEnabled = definition.SpeedLimitEnabled ?? baseline.SpeedLimitEnabled,
            SpeedLimitUnitsPerSecond = definition.SpeedLimitUnitsPerSecond ?? baseline.SpeedLimitUnitsPerSecond,
            SmartLimitInputAxis = smartAxis,
            SmartLimitMode = definition.SmartLimitMode ?? baseline.SmartLimitMode,
            SmartLimitTarget = definition.SmartLimitTarget ?? baseline.SmartLimitTarget,
            SmartLimitPoints = definition.SmartLimitPoints ?? baseline.SmartLimitPoints,
            LinkAxis = definition.LinkAxis is null ? baseline.LinkAxis : MergeMotionText(definition.LinkAxis, null, true)?.ToUpperInvariant(),
            LinkHasPriority = definition.LinkHasPriority ?? baseline.LinkHasPriority,
            MotionProvider = MergeMotionText(definition.MotionProvider, baseline.MotionProvider, authoritativeMotion),
            MotionProviderWithoutScript = definition.MotionProviderWithoutScript
                ?? (authoritativeMotion ? false : baseline.MotionProviderWithoutScript),
            MotionProviderWithAxis = MergeMotionText(definition.MotionProviderWithAxis, baseline.MotionProviderWithAxis, authoritativeMotion),
            MotionSeed = definition.MotionSeed ?? baseline.MotionSeed,
            MotionPattern = definition.MotionPattern ?? baseline.MotionPattern,
            MotionCurveDuration = definition.MotionCurveDuration ?? baseline.MotionCurveDuration,
            MotionCurveLooping = definition.MotionCurveLooping ?? baseline.MotionCurveLooping,
            MotionCurveSyncOnEnd = definition.MotionCurveSyncOnEnd ?? baseline.MotionCurveSyncOnEnd,
            MotionCurveInterpolation = ParseInterpolation(definition.MotionCurveInterpolation, baseline.MotionCurveInterpolation),
            MotionCurvePoints = definition.MotionCurvePoints ?? baseline.MotionCurvePoints,
            MotionLoopKeyframes = definition.MotionLoopKeyframes is null
                ? baseline.MotionLoopKeyframes
                : new KeyframeCollection(definition.MotionLoopKeyframes.Select(point => new Keyframe(point.Position, point.Value))),
            MotionLoopInterpolation = ParseInterpolation(definition.MotionLoopInterpolation, baseline.MotionLoopInterpolation)
        };
        try
        {
            configuration = new AxisConfiguration(standardAxis.Name, definition.Minimum,
                definition.Maximum, definition.Inverted, interpolation, definition.LimitEnabled,
                definition.LimitMinimum, definition.LimitMaximum,
                definition.MaximumTravel)
            {
                Playback = playback
            }.Normalize();
            return true;
        }
        catch (ArgumentException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static InterpolationType ParseInterpolation(string? value, InterpolationType fallback)
        => Enum.TryParse<InterpolationType>(value, true, out var parsed) && Enum.IsDefined(parsed) ? parsed : fallback;

    private static string? MergeMotionText(string? incoming, string? baseline, bool authoritative)
    {
        if (incoming is null)
            return authoritative ? null : baseline;
        var trimmed = incoming.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static DeviceAxisResponse ToResponse(AxisConfiguration configuration)
        => new(configuration.Axis, configuration.Minimum, configuration.Maximum,
            configuration.Inverted, configuration.Interpolation.ToString(),
            configuration.LimitEnabled, configuration.LimitMinimum, configuration.LimitMaximum,
            configuration.MaximumTravel,
            configuration.Playback.AutoHomeEnabled, configuration.Playback.AutoHomeDelay,
            configuration.Playback.AutoHomeDuration, configuration.Playback.AutoHomeTarget,
            configuration.Playback.ScriptInvert, configuration.Playback.ScriptScale,
            configuration.Playback.TimeOffsetSeconds, configuration.Playback.SpeedLimitEnabled,
            configuration.Playback.SpeedLimitUnitsPerSecond, configuration.Playback.LinkAxis,
            configuration.Playback.MotionProvider,
            configuration.Playback.MotionProviderWithoutScript,
            configuration.Playback.MotionProviderWithAxis,
            configuration.Playback.MotionSeed,
            configuration.Playback.MotionPattern,
            configuration.Playback.MotionCurveDuration,
            configuration.Playback.MotionCurveLooping,
            configuration.Playback.MotionCurveSyncOnEnd,
            configuration.Playback.MotionCurveInterpolation.ToString(),
            configuration.Playback.MotionCurvePoints,
            configuration.Playback.MotionLoopKeyframes?.Select(point => new MotionKeyframe(point.Position, point.Value)).ToArray(),
            configuration.Playback.MotionLoopInterpolation.ToString(), configuration.Playback.LinkHasPriority,
            configuration.Playback.SmartLimitInputAxis, configuration.Playback.SmartLimitMode,
            configuration.Playback.SmartLimitTarget, configuration.Playback.SmartLimitPoints,
            configuration.Playback.AutoHomeInsideScript);

    private static DeviceAxisDefinition ToDefinition(AxisConfiguration configuration)
        => new(configuration.Axis, configuration.Minimum, configuration.Maximum,
            configuration.Inverted, configuration.Interpolation.ToString(),
            configuration.LimitEnabled, configuration.LimitMinimum, configuration.LimitMaximum,
            configuration.MaximumTravel,
            configuration.Playback.AutoHomeEnabled, configuration.Playback.AutoHomeDelay,
            configuration.Playback.AutoHomeDuration, configuration.Playback.AutoHomeTarget,
            configuration.Playback.ScriptInvert, configuration.Playback.ScriptScale,
            configuration.Playback.TimeOffsetSeconds, configuration.Playback.SpeedLimitEnabled,
            configuration.Playback.SpeedLimitUnitsPerSecond, configuration.Playback.LinkAxis,
            configuration.Playback.MotionProvider,
            configuration.Playback.MotionProviderWithoutScript,
            configuration.Playback.MotionProviderWithAxis,
            configuration.Playback.MotionSeed,
            configuration.Playback.MotionPattern,
            configuration.Playback.MotionCurveDuration,
            configuration.Playback.MotionCurveLooping,
            configuration.Playback.MotionCurveSyncOnEnd,
            configuration.Playback.MotionCurveInterpolation.ToString(),
            configuration.Playback.MotionCurvePoints,
            configuration.Playback.MotionLoopKeyframes?.Select(point => new MotionKeyframe(point.Position, point.Value)).ToArray(),
            configuration.Playback.MotionLoopInterpolation.ToString(), configuration.Playback.LinkHasPriority,
            configuration.Playback.SmartLimitInputAxis, configuration.Playback.SmartLimitMode,
            configuration.Playback.SmartLimitTarget, configuration.Playback.SmartLimitPoints,
            configuration.Playback.AutoHomeInsideScript);

    private sealed record AxisSettingsDocument(int SchemaVersion, DeviceAxisDefinition[] Axes);

    private sealed record DeviceAxisDefinition(
        string Axis,
        double Minimum,
        double Maximum,
        bool Inverted,
        string Interpolation,
        bool LimitEnabled,
        double LimitMinimum,
        double LimitMaximum,
        double? MaximumTravel,
        bool? AutoHomeEnabled = null,
        double? AutoHomeDelay = null,
        double? AutoHomeDuration = null,
        double? AutoHomeTarget = null,
        bool? ScriptInvert = null,
        double? ScriptScale = null,
        double? TimeOffsetSeconds = null,
        bool? SpeedLimitEnabled = null,
        double? SpeedLimitUnitsPerSecond = null,
        string? LinkAxis = null,
        string? MotionProvider = null,
        bool? MotionProviderWithoutScript = null,
        string? MotionProviderWithAxis = null,
        long? MotionSeed = null,
        string? MotionPattern = null,
        double? MotionCurveDuration = null,
        bool? MotionCurveLooping = null,
        bool? MotionCurveSyncOnEnd = null,
        string? MotionCurveInterpolation = null,
        IReadOnlyList<MotionCurvePoint>? MotionCurvePoints = null,
        IReadOnlyList<MotionKeyframe>? MotionLoopKeyframes = null,
        string? MotionLoopInterpolation = null,
        bool? LinkHasPriority = null,
        string? SmartLimitInputAxis = null,
        string? SmartLimitMode = null,
        double? SmartLimitTarget = null,
        IReadOnlyList<SmartLimitPoint>? SmartLimitPoints = null,
        bool? AutoHomeInsideScript = null);
}
