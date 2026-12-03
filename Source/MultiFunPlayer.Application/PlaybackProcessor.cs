using MultiFunPlayer.Common;

namespace MultiFunPlayer.Application;

/// <summary>
/// Desktop-compatible per-axis playback policy. Mechanical range, inversion,
/// and static limits stay on <see cref="AxisConfiguration"/> and are applied
/// after this policy, so an existing calibration is not reused as a script scale.
/// </summary>
public readonly record struct MotionCurvePoint(double X, double Y);
public readonly record struct SmartLimitPoint(double X, double Y);

public sealed record PlaybackAxisOptions(
    bool AutoHomeEnabled = false,
    double AutoHomeDelay = 5,
    double AutoHomeDuration = 3,
    double? AutoHomeTarget = null,
    bool AutoHomeInsideScript = false,
    bool ScriptInvert = false,
    double ScriptScale = 1,
    double TimeOffsetSeconds = 0,
    bool SpeedLimitEnabled = false,
    double SpeedLimitUnitsPerSecond = 10,
    string? LinkAxis = null,
    bool LinkHasPriority = false,
    string? SmartLimitInputAxis = null,
    string SmartLimitMode = "Value",
    double SmartLimitTarget = 0.5,
    string? MotionProvider = null,
    bool MotionProviderWithoutScript = false,
    bool MotionProviderWhenPaused = false,
    bool MotionProviderFillGaps = false,
    double MotionProviderMinimumGapDuration = 5,
    double MotionProviderBlend = 0,
    bool MotionProviderSpeedLimitWithAxis = true,
    string? MotionProviderWithAxis = null,
    long MotionSeed = 1,
    int MotionOctaves = 1,
    double MotionPersistence = 1,
    double MotionLacunarity = 1,
    double MotionSpeed = 1,
    double MotionMinimum = 0,
    double MotionMaximum = 1,
    string MotionPattern = "Triangle",
    double MotionCurveDuration = 10,
    bool MotionCurveLooping = true,
    bool MotionCurveSyncOnEnd = true,
    InterpolationType MotionCurveInterpolation = InterpolationType.Linear,
    IReadOnlyList<MotionCurvePoint>? MotionCurvePoints = null,
    KeyframeCollection? MotionLoopKeyframes = null,
    InterpolationType MotionLoopInterpolation = InterpolationType.Pchip,
    IReadOnlyList<SmartLimitPoint>? SmartLimitPoints = null)
{
    public const double DefaultSyncDurationSeconds = 4;

    public static PlaybackAxisOptions Desktop(DeviceAxis axis)
    {
        var vibration = axis.Name.Length == 2 && axis.Name[0] == 'V' && char.IsDigit(axis.Name[1]);
        var rotation = axis.Name is "R0" or "R1" or "R2";
        return new PlaybackAxisOptions(
            AutoHomeEnabled: true,
            AutoHomeDelay: vibration ? 0 : 5,
            AutoHomeDuration: vibration ? 1 : 3,
            AutoHomeTarget: axis.DefaultValue,
            SmartLimitTarget: axis.DefaultValue,
            MotionProvider: rotation ? "Random" : null,
            MotionProviderWithoutScript: rotation,
            MotionProviderWithAxis: rotation ? "L0" : null,
            MotionSeed: axis.Name.Aggregate(17, (hash, character) => hash * 31 + character),
            MotionSpeed: rotation ? 0.3 : 1);
    }

    public static string? CanonicalPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return null;
        return pattern.Trim().ToLowerInvariant() switch
        {
            "triangle" => "Triangle",
            "sine" => "Sine",
            "doublebounce" or "double bounce" => "DoubleBounce",
            "sharpbounce" or "sharp bounce" => "SharpBounce",
            "saw" => "Saw",
            "square" => "Square",
            _ => null
        };
    }

    public PlaybackAxisOptions Normalize(string axis)
    {
        if (!double.IsFinite(ScriptScale) || ScriptScale < 0 || ScriptScale > 10)
            throw new ArgumentOutOfRangeException(nameof(ScriptScale), "Script scale must be between 0 and 10.");
        if (!double.IsFinite(TimeOffsetSeconds) || Math.Abs(TimeOffsetSeconds) > 3600)
            throw new ArgumentOutOfRangeException(nameof(TimeOffsetSeconds), "Time offset must be within ±3600 seconds.");
        if (!double.IsFinite(AutoHomeDelay) || AutoHomeDelay < 0 || AutoHomeDelay > 3600
            || !double.IsFinite(AutoHomeDuration) || AutoHomeDuration < 0 || AutoHomeDuration > 3600)
            throw new ArgumentOutOfRangeException(nameof(AutoHomeDelay), "Auto-home timing must be between 0 and 3600 seconds.");
        if (AutoHomeTarget is not null && (!double.IsFinite(AutoHomeTarget.Value) || AutoHomeTarget is < 0 or > 1))
            throw new ArgumentOutOfRangeException(nameof(AutoHomeTarget), "Auto-home target must be between 0 and 1.");
        if (!double.IsFinite(SpeedLimitUnitsPerSecond) || SpeedLimitUnitsPerSecond <= 0 || SpeedLimitUnitsPerSecond > 1000)
            throw new ArgumentOutOfRangeException(nameof(SpeedLimitUnitsPerSecond),
                "Speed limit must be greater than 0 and no more than 1000 units per second.");
        if (SmartLimitMode is not ("Value" or "Speed"))
            throw new ArgumentOutOfRangeException(nameof(SmartLimitMode), "Smart limit mode must be Value or Speed.");
        if (!double.IsFinite(SmartLimitTarget) || SmartLimitTarget is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(SmartLimitTarget), "Smart limit target must be between 0 and 1.");
        if (SmartLimitPoints is { } points)
        {
            if (points.Count > 64)
                throw new ArgumentOutOfRangeException(nameof(SmartLimitPoints), "A smart limit curve can have at most 64 points.");
            var previous = 0d;
            foreach (var point in points)
            {
                if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || point.X < previous
                    || point.X > 100 || point.Y is < 0 or > 100)
                    throw new ArgumentOutOfRangeException(nameof(SmartLimitPoints),
                        "Smart limit points must be ordered by X and both coordinates must be in 0..100.");
                previous = point.X;
            }
        }
        if (LinkAxis is not null && LinkAxis.Equals(axis, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentOutOfRangeException(nameof(LinkAxis), "An axis cannot link to itself.");
        if (MotionOctaves is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(MotionOctaves), "Random octaves must be between 1 and 8.");
        if (!double.IsFinite(MotionPersistence) || MotionPersistence <= 0 || MotionPersistence > 8)
            throw new ArgumentOutOfRangeException(nameof(MotionPersistence), "Random persistence must be between 0 and 8.");
        if (!double.IsFinite(MotionLacunarity) || MotionLacunarity < 0.1 || MotionLacunarity > 2)
            throw new ArgumentOutOfRangeException(nameof(MotionLacunarity), "Random lacunarity must be between 0.1 and 2.");
        if (!double.IsFinite(MotionSpeed) || MotionSpeed < 0.01 || MotionSpeed > 100)
            throw new ArgumentOutOfRangeException(nameof(MotionSpeed), "Random speed must be between 0.01 and 100.");
        if (!double.IsFinite(MotionMinimum) || !double.IsFinite(MotionMaximum)
            || MotionMinimum is < 0 or > 1 || MotionMaximum is < 0 or > 1 || MotionMinimum > MotionMaximum)
            throw new ArgumentOutOfRangeException(nameof(MotionMinimum), "Random range must be inside 0..1 with minimum <= maximum.");
        if (CanonicalPattern(MotionPattern) is null)
            throw new ArgumentOutOfRangeException(nameof(MotionPattern),
                "Pattern must be Triangle, Sine, DoubleBounce, SharpBounce, Saw, or Square.");
        if (!double.IsFinite(MotionCurveDuration) || MotionCurveDuration < 1 || MotionCurveDuration > 60)
            throw new ArgumentOutOfRangeException(nameof(MotionCurveDuration), "Custom curve duration must be between 1 and 60 seconds.");
        if (!Enum.IsDefined(MotionCurveInterpolation) || !Enum.IsDefined(MotionLoopInterpolation))
            throw new ArgumentOutOfRangeException(nameof(MotionCurveInterpolation), "Motion interpolation is not supported.");
        if (MotionCurvePoints is not null)
        {
            if (MotionCurvePoints.Count > 64)
                throw new ArgumentOutOfRangeException(nameof(MotionCurvePoints), "A custom curve can have at most 64 points.");
            foreach (var point in MotionCurvePoints)
            {
                if (!double.IsFinite(point.X) || point.X < 0 || point.X > MotionCurveDuration
                    || !double.IsFinite(point.Y) || point.Y is < 0 or > 1)
                    throw new ArgumentOutOfRangeException(nameof(MotionCurvePoints),
                        "Curve points must lie inside the duration and the 0..1 range.");
            }
        }
        return this with { MotionPattern = CanonicalPattern(MotionPattern)! };
    }
}

public sealed record PlaybackSyncOptions(
    double DurationSeconds = PlaybackAxisOptions.DefaultSyncDurationSeconds,
    double GlobalOffsetSeconds = 0,
    bool SyncOnScriptStart = true,
    bool SyncOnScriptEnd = true,
    bool SyncOnPlayPause = true,
    bool SyncOnSeek = true,
    bool SyncOnAutoHomeStartEnd = true,
    bool SyncOnScriptResourceChanged = true)
{
    public PlaybackSyncOptions Normalize()
    {
        if (!double.IsFinite(DurationSeconds) || DurationSeconds < 0 || DurationSeconds > 3600)
            throw new ArgumentOutOfRangeException(nameof(DurationSeconds));
        if (!double.IsFinite(GlobalOffsetSeconds) || Math.Abs(GlobalOffsetSeconds) > 3600)
            throw new ArgumentOutOfRangeException(nameof(GlobalOffsetSeconds));
        return this;
    }
}

/// <summary>One deterministic playback step. Missing values stay unset instead of becoming 0.</summary>
public sealed record PlaybackSample(
    double? Value,
    bool InsideScript,
    bool SyncActive,
    bool AutoHomeActive,
    bool SpeedLimited,
    bool SmartLimited)
{
    /// <summary>Clamped interpolation result before script scale, inversion and subsequent axis policies.</summary>
    public double? RawScriptValue { get; init; }
}

/// <summary>
/// Portable copy of the desktop axis loop in <c>ScriptViewModel.UpdateThread</c>.
/// It is intentionally independent from the WPF host so tests can replay fixed
/// deltas. Random motion uses Core <see cref="OpenSimplex"/> with an explicit seed.
/// Desktop itself draws <c>Random.Shared.NextInt64()</c> and has no seed injection,
/// so a live desktop session is not bit-identical until that seed is frozen.
/// </summary>
public sealed class PlaybackSession
{
    private const int BeforeScript = -1;
    private const int AfterScript = int.MaxValue;
    private const int Invalid = int.MinValue;
    private readonly Dictionary<string, AxisRuntime> _axes = new(StringComparer.OrdinalIgnoreCase);

    public PlaybackSyncOptions Sync { get; set; } = new();
    public bool NeedsTicks { get; private set; }

    public IReadOnlyDictionary<string, PlaybackSample> Step(
        double mediaPositionSeconds,
        double deltaSeconds,
        bool isPlaying,
        IReadOnlyDictionary<string, KeyframeCollection> tracks,
        IReadOnlyDictionary<string, AxisConfiguration> configurations,
        IReadOnlyList<string>? detachedAxes = null, bool discardDetachedHistory = false,
        List<PolledAxisEvent>? polledEvents = null)
    {
        var delta = double.IsFinite(deltaSeconds) ? Math.Clamp(deltaSeconds, 0, 0.25) : 0;
        var order = configurations.Keys
            .Concat(tracks.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var resolved = new Dictionary<string, KeyframeCollection?>(StringComparer.OrdinalIgnoreCase);
        foreach (var axis in order)
            resolved[axis] = ResolveTrack(axis, tracks, configurations, [], detachedAxes);

        foreach (var axis in order)
        {
            var runtime = RuntimeFor(axis);
            var track = resolved[axis];
            var detached = detachedAxes?.Contains(axis, StringComparer.OrdinalIgnoreCase) == true;
            if (discardDetachedHistory && (detached || runtime.ExplicitlyDetached))
                _axes[axis] = runtime = new AxisRuntime();
            if (!ReferenceEquals(runtime.Track, track) || runtime.ExplicitlyDetached != detached)
            {
                var wasDetached = runtime.ExplicitlyDetached;
                // Explicit unload within the same resource preserves the committed
                // value for auto-home. Implicit track loss must never carry stale axes.
                if (track is null && !detached)
                    _axes[axis] = runtime = new AxisRuntime();
                if (wasDetached != detached && !discardDetachedHistory && Sync.SyncOnScriptResourceChanged)
                    runtime.SyncTime = Sync.DurationSeconds;
                runtime.ExplicitlyDetached = detached;
                runtime.Track = track;
                runtime.Index = Invalid;
            }
            runtime.Name = axis;
            var configuration = configurations.GetValueOrDefault(axis);
            var playback = configuration?.Playback ?? new PlaybackAxisOptions();
            runtime.Begin();
            runtime.SmartLimitInputSnapshot = runtime.LastValue;
            if (polledEvents is not null) runtime.IndexBeforePolledStep = runtime.Index;
            UpdateScript(runtime, track, mediaPositionSeconds, configuration, playback);
            UpdateMotion(runtime, delta, isPlaying, playback);
        }

        var samples = new Dictionary<string, PlaybackSample>(StringComparer.OrdinalIgnoreCase);
        NeedsTicks = false;
        foreach (var axis in order)
        {
            var runtime = _axes[axis];
            var configuration = configurations.GetValueOrDefault(axis);
            var playback = configuration?.Playback ?? new PlaybackAxisOptions();
            var defaultValue = DeviceAxis.Parse(axis)?.DefaultValue ?? 0.5;
            CalculateFinal(runtime, delta, isPlaying, playback, defaultValue);
            var pendingHome = playback.AutoHomeEnabled && double.IsFinite(runtime.Value)
                && (!isPlaying || playback.AutoHomeInsideScript || runtime.Index < 0 || runtime.Index == AfterScript)
                && runtime.AutoHomeTime <= playback.AutoHomeDelay + playback.AutoHomeDuration
                && Math.Abs(runtime.Value - (playback.AutoHomeTarget ?? defaultValue)) >= 0.00001;
            NeedsTicks |= pendingHome || runtime.SyncTime > 0 || runtime.SpeedLimited || runtime.MotionAdvancing;
            samples[axis] = runtime.Sample();
            if (polledEvents is not null) AppendPolledEvent(runtime, playback, defaultValue, polledEvents);
        }
        // Desktop finishes all axis calculations before publishing their new
        // state. Linked motion must see the peer's previous completed speed,
        // regardless of the two axis names' evaluation order.
        foreach (var axis in order)
            _axes[axis].Commit(delta);
        return samples;
    }

    private static void AppendPolledEvent(AxisRuntime runtime, PlaybackAxisOptions playback,
        double defaultValue, List<PolledAxisEvent> events)
    {
        if (!runtime.LastAutoHome && runtime.AutoHomeActive)
        {
            events.Add(new(runtime.Name, PolledAxisEventKind.AutoHome,
                playback.AutoHomeTarget ?? defaultValue, playback.AutoHomeDuration));
        }
        else if (runtime.IndexBeforePolledStep != runtime.Index)
        {
            var track = runtime.Track;
            var index = runtime.Index;
            var from = track is not null && ValidIndex(track, index) ? track[index] : null;
            // BeforeScript (-1) still has a target. AfterScript (int.MaxValue)
            // does not; avoid accidental wrap to an otherwise unrelated index.
            var to = track is not null && index < int.MaxValue && ValidIndex(track, index + 1) ? track[index + 1] : null;
            events.Add(PolledAxisEvent.Script(runtime.Name, from, to,
                playback.SpeedLimitEnabled ? playback.SpeedLimitUnitsPerSecond : null));
        }
    }

    public void NotifySeek()
    {
        if (Sync.SyncOnSeek)
            ResetSync();
    }

    public void NotifyPlayPause()
    {
        if (Sync.SyncOnPlayPause)
            ResetSync();
    }

    public void NotifyScriptChanged()
    {
        if (Sync.SyncOnScriptResourceChanged)
            ResetSync();
    }

    private void ResetSync()
    {
        foreach (var runtime in _axes.Values)
            runtime.SyncTime = Sync.DurationSeconds;
    }

    private KeyframeCollection? ResolveTrack(string axis,
        IReadOnlyDictionary<string, KeyframeCollection> tracks,
        IReadOnlyDictionary<string, AxisConfiguration> configurations,
        HashSet<string> stack, IReadOnlyList<string>? detachedAxes)
    {
        if (detachedAxes?.Contains(axis, StringComparer.OrdinalIgnoreCase) == true || !stack.Add(axis))
            return null;
        tracks.TryGetValue(axis, out var own);
        var link = configurations.GetValueOrDefault(axis)?.Playback.LinkAxis;
        if (!string.IsNullOrWhiteSpace(link)
            && ((configurations[axis].Playback.LinkHasPriority) || own is null || own.Count == 0))
            return ResolveTrack(link, tracks, configurations, stack, detachedAxes);
        return own;
    }

    private AxisRuntime RuntimeFor(string axis)
    {
        if (!_axes.TryGetValue(axis, out var runtime))
            _axes[axis] = runtime = new AxisRuntime();
        return runtime;
    }

    private static bool ValidIndex(KeyframeCollection keyframes, int index)
        => index >= 0 && index < keyframes.Count;

    private static bool Changed(double last, double current)
        => Math.Abs(last - current) > 0.000001 || (double.IsFinite(current) ^ double.IsFinite(last));

    private void UpdateScript(AxisRuntime runtime, KeyframeCollection? keyframes,
        double mediaPosition, AxisConfiguration? configuration, PlaybackAxisOptions playback)
    {
        if (keyframes is null || keyframes.Count == 0)
            return;
        var axisPosition = mediaPosition - Sync.GlobalOffsetSeconds - playback.TimeOffsetSeconds;
        var shouldSearch = runtime.Index == Invalid
            || (ValidIndex(keyframes, runtime.Index) && keyframes[runtime.Index].Position > axisPosition)
            || (runtime.Index == AfterScript && keyframes[^1].Position > axisPosition);
        if (shouldSearch)
            runtime.Index = keyframes.SearchForIndexBefore(axisPosition);
        if (runtime.Index == AfterScript)
            return;

        var before = runtime.Index;
        runtime.Index = keyframes.AdvanceIndex(runtime.Index, axisPosition);
        if (Sync.SyncOnScriptStart && before == BeforeScript && runtime.Index >= 0)
            runtime.SyncTime = Sync.DurationSeconds;
        if (!ValidIndex(keyframes, runtime.Index) || !ValidIndex(keyframes, runtime.Index + 1))
        {
            if (Sync.SyncOnScriptEnd && runtime.Index + 1 >= keyframes.Count)
            {
                runtime.Index = AfterScript;
                runtime.SyncTime = Sync.DurationSeconds;
            }
            return;
        }
        if (runtime.Index == BeforeScript)
            return;

        runtime.InsideGap = keyframes.IsGap(runtime.Index);
        runtime.GapDuration = runtime.InsideGap ? keyframes.GapDuration(runtime.Index) : 0;
        var scriptValue = MathUtils.Clamp01(keyframes.Interpolate(runtime.Index, axisPosition,
            configuration?.Interpolation ?? InterpolationType.Pchip));
        runtime.RawScriptValue = scriptValue;
        var origin = DeviceAxis.Parse(runtime.Name)?.DefaultValue ?? 0.5;
        runtime.ScriptValue = MathUtils.Clamp01(origin + (scriptValue - origin) * playback.ScriptScale);
        if (playback.ScriptInvert)
            runtime.ScriptValue = 1 - runtime.ScriptValue;
    }

    private void UpdateMotion(AxisRuntime runtime, double delta, bool isPlaying, PlaybackAxisOptions playback)
    {
        if (string.IsNullOrWhiteSpace(playback.MotionProvider))
            return;
        var provider = playback.MotionProvider.Trim();
        if (!runtime.MotionKind.Equals(provider, StringComparison.OrdinalIgnoreCase))
        {
            runtime.MotionKind = provider;
            runtime.MotionTime = 0;
            runtime.MotionIndex = -1;
            runtime.ProviderValue = double.NaN;
            runtime.Noise = null;
            runtime.CurveKeyframes = null;
            runtime.CurveStamp = null;
            runtime.MotionPlaying = true;
        }

        var inside = runtime.Index >= 0 && runtime.Index != AfterScript;
        var gapFill = false;
        if (playback.MotionProviderFillGaps && runtime.InsideGap
            && runtime.GapDuration >= playback.MotionProviderMinimumGapDuration)
        {
            if (!runtime.LastInsideGap)
                runtime.SyncTime = Sync.DurationSeconds;
            gapFill = true;
        }
        else if (playback.MotionProviderFillGaps && runtime.LastInsideGap
            && runtime.LastGapDuration >= playback.MotionProviderMinimumGapDuration)
        {
            runtime.SyncTime = Sync.DurationSeconds;
        }

        var shouldUpdate = (playback.MotionProviderWhenPaused || isPlaying)
            && (gapFill || playback.MotionProviderWithoutScript || inside);
        if (shouldUpdate && !string.IsNullOrWhiteSpace(playback.MotionProviderWithAxis))
        {
            // Desktop reads the linked axis state from the previous completed tick.
            if (!_axes.TryGetValue(playback.MotionProviderWithAxis, out var linked)
                || !linked.Dirty || linked.AutoHomeActive)
                shouldUpdate = false;
        }

        if (shouldUpdate)
        {
            var sample = provider.ToLowerInvariant() switch
            {
                "random" => SampleRandom(runtime, delta, playback),
                "pattern" => SamplePattern(runtime, delta, playback),
                "customcurve" or "custom curve" => SampleCurve(runtime, delta, playback),
                "loopingscript" or "looping script" => SampleLoop(runtime, delta, playback),
                _ => double.NaN
            };
            if (double.IsFinite(sample))
            {
                runtime.ProviderValue = sample;
                runtime.MotionAdvancing = true;
            }
            else if (provider.Contains("curve", StringComparison.OrdinalIgnoreCase) && !runtime.MotionPlaying)
                runtime.ProviderValue = double.NaN;
        }

        if (!double.IsFinite(runtime.ProviderValue))
            return;

        var blend = inside && !gapFill ? MathUtils.Clamp01(playback.MotionProviderBlend) : 1;
        var from = double.IsFinite(runtime.ScriptValue) ? runtime.ScriptValue : (DeviceAxis.Parse(runtime.Name)?.DefaultValue ?? 0.5);
        runtime.MotionValue = MathUtils.Clamp01(MathUtils.Lerp(from, runtime.ProviderValue, blend));
    }

    private static double SampleRandom(AxisRuntime runtime, double delta, PlaybackAxisOptions playback)
    {
        if (runtime.Noise is null || runtime.NoiseSeed != playback.MotionSeed)
        {
            runtime.Noise = new OpenSimplex(playback.MotionSeed);
            runtime.NoiseSeed = playback.MotionSeed;
            runtime.MotionTime = 0;
            runtime.ProviderValue = double.NaN;
        }

        var noise = runtime.Noise!.Calculate2D(runtime.MotionTime, runtime.MotionTime,
            playback.MotionOctaves, playback.MotionPersistence, playback.MotionLacunarity);
        var value = MathUtils.Clamp01(MathUtils.Map(noise, -1, 1, playback.MotionMinimum, playback.MotionMaximum));
        runtime.MotionTime += playback.MotionSpeed * delta;
        return value;
    }

    private static double SamplePattern(AxisRuntime runtime, double delta, PlaybackAxisOptions playback)
    {
        var t = MathUtils.Clamp01(runtime.MotionTime % 4 / 4);
        var shaped = PlaybackAxisOptions.CanonicalPattern(playback.MotionPattern) switch
        {
            "Triangle" => Math.Abs(Math.Abs(t * 2 - 1.5) - 1),
            "Sine" => -Math.Sin(t * Math.PI * 2) / 2 + 0.5,
            "DoubleBounce" => DoubleBounce(t),
            "SharpBounce" => SharpBounce(t),
            "Saw" => t,
            "Square" => t < 0.5 ? 1 : 0,
            _ => 0d
        };
        runtime.MotionTime += playback.MotionSpeed * delta;
        return MathUtils.Clamp01(MathUtils.Map(shaped, 0, 1, playback.MotionMinimum, playback.MotionMaximum));

        static double DoubleBounce(double time)
        {
            var x = time * Math.PI * 2 - Math.PI / 4;
            return -(Math.Pow(Math.Sin(x), 5) + Math.Pow(Math.Cos(x), 5)) / 2 + 0.5;
        }

        static double SharpBounce(double time)
        {
            var x = (time + 0.41957) * Math.PI / 2;
            var s = Math.Sin(x) * Math.Sin(x);
            var c = Math.Cos(x) * Math.Cos(x);
            return Math.Sqrt(Math.Max(c - s, s - c));
        }
    }

    private double SampleCurve(AxisRuntime runtime, double delta, PlaybackAxisOptions playback)
    {
        var points = playback.MotionCurvePoints is { Count: > 0 }
            ? playback.MotionCurvePoints
            : OneOrigin;
        var stamp = CurveStamp(playback, points);
        if (runtime.CurveKeyframes is null || runtime.CurveStamp != stamp)
        {
            runtime.CurveKeyframes = BuildCurve(playback, points);
            runtime.CurveStamp = stamp;
            runtime.MotionIndex = runtime.CurveKeyframes.SearchForIndexBefore(runtime.MotionTime);
        }

        var keyframes = runtime.CurveKeyframes;
        if (!runtime.MotionPlaying || keyframes is null)
            return double.NaN;
        if (runtime.MotionTime >= playback.MotionCurveDuration || runtime.MotionIndex + 1 >= keyframes.Count)
        {
            runtime.MotionTime = 0;
            runtime.MotionIndex = -1;
            runtime.MotionPlaying = playback.MotionCurveLooping;
            if (!playback.MotionCurveLooping)
            {
                if (playback.MotionCurveSyncOnEnd)
                    runtime.SyncTime = Sync.DurationSeconds;
                return double.NaN;
            }
        }

        runtime.MotionIndex = keyframes.AdvanceIndex(runtime.MotionIndex, runtime.MotionTime);
        if (!ValidIndex(keyframes, runtime.MotionIndex) || !ValidIndex(keyframes, runtime.MotionIndex + 1))
            return double.NaN;
        var shaped = MathUtils.Clamp01(keyframes.Interpolate(runtime.MotionIndex, runtime.MotionTime, playback.MotionCurveInterpolation));
        runtime.MotionTime += playback.MotionSpeed * delta;
        return MathUtils.Clamp01(MathUtils.Map(shaped, 0, 1, playback.MotionMinimum, playback.MotionMaximum));
    }

    private static readonly MotionCurvePoint[] OneOrigin = [new(0, 0)];

    private static string CurveStamp(PlaybackAxisOptions playback, IReadOnlyList<MotionCurvePoint> points)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(playback.MotionCurveDuration).Append('|').Append(playback.MotionCurveLooping).Append('|')
            .Append(playback.MotionCurveInterpolation).Append('|');
        foreach (var point in points)
            builder.Append(point.X).Append(',').Append(point.Y).Append(';');
        return builder.ToString();
    }

    private static KeyframeCollection BuildCurve(PlaybackAxisOptions playback, IReadOnlyList<MotionCurvePoint> points)
    {
        var duration = playback.MotionCurveDuration;
        if (playback.MotionCurveLooping && points.Count != 1)
        {
            var minimum = playback.MotionCurveInterpolation switch
            {
                InterpolationType.Makima => 3,
                InterpolationType.Pchip => 2,
                _ => 1
            };
            var tileCount = (int)Math.Ceiling(Math.Max(0, (minimum - points.Count) / (double)points.Count)) + 1;
            var takeCount = Math.Min(minimum, points.Count);
            var frames = new KeyframeCollection(points.Count + 2 * takeCount * tileCount);
            for (var i = tileCount; i >= 1; i--)
                foreach (var point in points.TakeLast(takeCount))
                    frames.Add(point.X - i * duration, point.Y);
            foreach (var point in points)
                frames.Add(point.X, point.Y);
            for (var i = 1; i <= tileCount; i++)
                foreach (var point in points.Take(takeCount))
                    frames.Add(point.X + i * duration, point.Y);
            return frames;
        }

        var simple = new KeyframeCollection(points.Count + 2);
        simple.Add(0, points[0].Y);
        foreach (var point in points)
            simple.Add(point.X, point.Y);
        simple.Add(duration, points[^1].Y);
        return simple;
    }

    private static double SampleLoop(AxisRuntime runtime, double delta, PlaybackAxisOptions playback)
    {
        var keyframes = playback.MotionLoopKeyframes;
        if (keyframes is null || keyframes.Count == 0)
            return double.NaN;
        var start = keyframes[0].Position;
        var end = keyframes[^1].Position;
        if (runtime.MotionTime == 0 && runtime.MotionIndex < 0)
            runtime.MotionTime = start;
        if (runtime.MotionTime >= end || runtime.MotionIndex + 1 >= keyframes.Count)
        {
            runtime.MotionIndex = -1;
            runtime.MotionTime = start;
        }

        runtime.MotionIndex = keyframes.AdvanceIndex(runtime.MotionIndex, runtime.MotionTime);
        if (!ValidIndex(keyframes, runtime.MotionIndex) || !ValidIndex(keyframes, runtime.MotionIndex + 1))
            return double.NaN;
        var shaped = MathUtils.Clamp01(keyframes.Interpolate(runtime.MotionIndex, runtime.MotionTime, playback.MotionLoopInterpolation));
        runtime.MotionTime += playback.MotionSpeed * delta;
        return MathUtils.Clamp01(MathUtils.Map(shaped, 0, 1, playback.MotionMinimum, playback.MotionMaximum));
    }

    private void CalculateFinal(AxisRuntime runtime, double delta, bool isPlaying,
        PlaybackAxisOptions playback, double defaultValue)
    {
        runtime.Value = runtime.LastValue;
        var inside = runtime.Index >= 0 && runtime.Index != AfterScript;
        var scriptDirty = Changed(runtime.LastScriptValue, runtime.ScriptValue);
        var motionDirty = Changed(runtime.LastMotionValue, runtime.MotionValue);
        var autoHome = playback.AutoHomeEnabled && double.IsFinite(runtime.Value)
            && !(!playback.AutoHomeInsideScript && inside && isPlaying)
            && !scriptDirty && !motionDirty;
        if (!autoHome)
        {
            runtime.AutoHomeTime = 0;
            runtime.AutoHomeStart = double.NaN;
            runtime.AutoHomeActive = false;
        }

        if (double.IsFinite(runtime.ScriptValue))
            runtime.Value = runtime.ScriptValue;
        if (double.IsFinite(runtime.MotionValue))
            runtime.Value = LimitMotionToAxis(runtime, delta, playback) ?? runtime.MotionValue;

        if (autoHome)
            UpdateAutoHome(runtime, delta, playback, defaultValue);
        if (Sync.SyncOnAutoHomeStartEnd && runtime.LastAutoHome && !runtime.AutoHomeActive)
            runtime.SyncTime = Sync.DurationSeconds;
        UpdateSync(runtime, delta, defaultValue);
        UpdateSmartLimit(runtime, playback);
        UpdateSpeed(runtime, delta, playback);
    }

    private double? LimitMotionToAxis(AxisRuntime runtime, double delta, PlaybackAxisOptions playback)
    {
        if (!playback.MotionProviderSpeedLimitWithAxis || string.IsNullOrWhiteSpace(playback.MotionProviderWithAxis))
            return null;
        if (!_axes.TryGetValue(playback.MotionProviderWithAxis, out var other) || !double.IsFinite(other.Speed))
            return null;
        if (!double.IsFinite(delta) || delta <= 1e-9 || !double.IsFinite(runtime.LastValue))
            return null;
        var step = runtime.MotionValue - runtime.LastValue;
        var speed = Math.Abs(step / delta);
        var max = Math.Abs(other.Speed);
        if (!double.IsFinite(max) || speed <= max)
            return null;
        return MathUtils.Clamp01(runtime.LastValue + max * delta * Math.Sign(step));
    }

    private static void UpdateAutoHome(AxisRuntime runtime, double delta, PlaybackAxisOptions playback, double defaultValue)
    {
        runtime.AutoHomeTime += delta;
        var delay = playback.AutoHomeDelay;
        var duration = playback.AutoHomeDuration;
        var t = (delay, duration) switch
        {
            (< 0.001, < 0.001) => 1,
            (< 0.001, _) => runtime.AutoHomeTime / duration,
            (_, < 0.001) => runtime.AutoHomeTime <= delay ? 0 : 1,
            _ => (runtime.AutoHomeTime - delay) / duration
        };
        var target = playback.AutoHomeTarget ?? defaultValue;
        if (t < 0)
        {
            runtime.AutoHomeActive = false;
            return;
        }
        runtime.AutoHomeActive = true;
        if (t == 0)
            return;
        if (t >= 1 && Math.Abs(runtime.Value - target) < 0.00001)
        {
            runtime.Value = target;
            return;
        }
        if (!double.IsFinite(runtime.AutoHomeStart))
            runtime.AutoHomeStart = double.IsFinite(runtime.LastValue) ? runtime.LastValue : defaultValue;
        t = MathUtils.Clamp01(t);
        runtime.Value = MathUtils.Clamp01(MathUtils.Lerp(runtime.AutoHomeStart, target, t * t * (3 - 2 * t)));
    }

    private void UpdateSync(AxisRuntime runtime, double delta, double defaultValue)
    {
        if (runtime.SyncTime <= 0)
            return;
        var duration = Sync.DurationSeconds;
        var progress = duration < 0.001
            ? 1
            : MathUtils.Clamp01(Math.Pow(2, -10 * MathUtils.Clamp01(runtime.SyncTime / duration)));
        runtime.SyncTime -= delta;
        if (runtime.AutoHomeActive || !double.IsFinite(runtime.Value))
            return;
        var from = double.IsFinite(runtime.LastValue) ? runtime.LastValue : defaultValue;
        runtime.Value = MathUtils.Clamp01(MathUtils.Lerp(from, runtime.Value, progress));
    }

    private void UpdateSmartLimit(AxisRuntime runtime, PlaybackAxisOptions playback)
    {
        if (string.IsNullOrWhiteSpace(playback.SmartLimitInputAxis) || !double.IsFinite(runtime.Value))
            return;
        if (!_axes.TryGetValue(playback.SmartLimitInputAxis, out var input)
            || !double.IsFinite(input.SmartLimitInputSnapshot) || playback.SmartLimitPoints is { Count: 0 })
            return;
        var x = input.SmartLimitInputSnapshot * 100;
        var factor = SmartLimitFactor(playback.SmartLimitPoints, x);
        runtime.SmartLimited = factor < 1;
        runtime.Value = playback.SmartLimitMode switch
        {
            "Value" => MathUtils.Clamp01(MathUtils.Lerp(playback.SmartLimitTarget, runtime.Value, factor)),
            "Speed" when double.IsFinite(runtime.LastValue)
                => MathUtils.Clamp01(MathUtils.Lerp(runtime.LastValue, runtime.Value, Math.Pow(factor, 4))),
            _ => runtime.Value
        };
    }

    private static readonly IReadOnlyList<SmartLimitPoint> DefaultSmartLimitPoints =
        Array.AsReadOnly<SmartLimitPoint>([new(25, 100), new(90, 0)]);

    private static double SmartLimitFactor(IReadOnlyList<SmartLimitPoint>? configured, double x)
    {
        var points = configured ?? DefaultSmartLimitPoints;
        if (x < points[0].X)
            return points[0].Y / 100;
        for (var i = 0; i + 1 < points.Count; i++)
        {
            var from = points[i];
            var to = points[i + 1];
            if (x >= from.X && x < to.X)
                return Interpolation.Linear(from.X, from.Y, to.X, to.Y, x) / 100;
        }
        return points[^1].Y / 100;
    }

    private static void UpdateSpeed(AxisRuntime runtime, double delta, PlaybackAxisOptions playback)
    {
        if (!playback.SpeedLimitEnabled || !double.IsFinite(runtime.Value) || !double.IsFinite(runtime.LastValue)
            || delta <= 1e-9)
            return;
        var speed = (runtime.Value - runtime.LastValue) / delta;
        if (Math.Abs(speed) < playback.SpeedLimitUnitsPerSecond)
            return;
        runtime.SpeedLimited = true;
        runtime.Value = MathUtils.Clamp01(runtime.LastValue
            + playback.SpeedLimitUnitsPerSecond * delta * Math.Sign(speed));
    }

    private sealed class AxisRuntime
    {
        public string Name { get; set; } = "";
        public KeyframeCollection? Track { get; set; }
        public bool ExplicitlyDetached { get; set; }
        public int Index { get; set; } = Invalid;
        public int IndexBeforePolledStep { get; set; }
        public double Value { get; set; } = double.NaN;
        public double LastValue { get; set; } = double.NaN;
        public double ScriptValue { get; set; } = double.NaN;
        public double? RawScriptValue { get; set; }
        public double LastScriptValue { get; set; } = double.NaN;
        public double MotionValue { get; set; } = double.NaN;
        public double LastMotionValue { get; set; } = double.NaN;
        public double MotionTime { get; set; }
        public string MotionKind { get; set; } = "";
        public int MotionIndex { get; set; } = -1;
        public bool MotionPlaying { get; set; } = true;
        public bool MotionAdvancing { get; set; }
        public KeyframeCollection? CurveKeyframes { get; set; }
        public string? CurveStamp { get; set; }
        public double GapDuration { get; set; }
        public double LastGapDuration { get; set; }
        public bool LastInsideGap { get; set; }
        public OpenSimplex? Noise { get; set; }
        public long NoiseSeed { get; set; }
        public double ProviderValue { get; set; } = double.NaN;
        public bool Dirty { get; set; }
        public double SyncTime { get; set; }
        public double AutoHomeTime { get; set; }
        public double AutoHomeStart { get; set; } = double.NaN;
        public bool AutoHomeActive { get; set; }
        public bool LastAutoHome { get; set; }
        public bool InsideGap { get; set; }
        public bool SpeedLimited { get; set; }
        public bool SmartLimited { get; set; }
        // Captured for all axes before any current-frame output is committed.
        public double SmartLimitInputSnapshot { get; set; } = double.NaN;
        public double Speed { get; set; } = double.NaN;

        public void Begin()
        {
            ScriptValue = double.NaN;
            RawScriptValue = null;
            MotionValue = double.NaN;
            MotionAdvancing = false;
            SpeedLimited = false;
            SmartLimited = false;
            InsideGap = false;
            GapDuration = 0;
        }

        public PlaybackSample Sample()
            => new(double.IsFinite(Value) ? Value : null,
                Index >= 0 && Index != AfterScript,
                SyncTime > 0,
                AutoHomeActive,
                SpeedLimited,
                SmartLimited) { RawScriptValue = RawScriptValue };

        public void Commit(double delta)
        {
            Dirty = Changed(LastValue, Value);
            if (double.IsFinite(Value) && double.IsFinite(LastValue) && delta > 1e-9)
                Speed = (LastValue - Value) / delta;
            LastValue = Value;
            LastScriptValue = ScriptValue;
            LastMotionValue = MotionValue;
            LastAutoHome = AutoHomeActive;
            LastInsideGap = InsideGap;
            LastGapDuration = GapDuration;
        }
    }
}

public static class PlaybackRates
{
    public const int MinimumHz = 1;
    /// <summary>Desktop fixed output accepts intervals down to 3 ms, about 333 Hz.</summary>
    public const int MaximumHz = 333;
    /// <summary>Desktop fixed output default is 10 ms, 100 Hz. The browser snapshot stays slower.</summary>
    public const int DefaultHz = 100;
    public const int MaximumUiSnapshotHz = 20;
}
