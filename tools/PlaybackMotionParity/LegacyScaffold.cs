using System.Windows;
using MultiFunPlayer.Common;

// Plumbing for legacy method bodies injected verbatim from the pinned revision.
// The desktop manager's initially missing per-axis cache is separate from each
// provider's CLR-default Value; every completed Update copies Value to the cache.
internal abstract class ProviderKernel
{
    public double Value { get; protected set; }
    public double Speed { get; set; } = 1;
    public double Minimum { get; set; }
    public double Maximum { get; set; } = 1;
    public int SyncRequests { get; private set; }
    protected void RequestSync() => SyncRequests++;
    public abstract void Update(double deltaTime);
}
internal sealed partial class RandomKernel(long seed, int octaves, double persistence, double lacunarity) : ProviderKernel
{
    private readonly OpenSimplex _noise = new(seed);
    private double _time;
    private int Octaves => octaves;
    private double Persistence => persistence;
    private double Lacunarity => lacunarity;
}
internal sealed partial class PatternKernel : ProviderKernel
{
    private double _time;
    public PatternType Pattern { get; init; }
}
internal sealed partial class CurveKernel : ProviderKernel
{
    private readonly Lock _stateLock = new();
    private int _index = -1;
    private KeyframeCollection? _keyframes;
    private bool _playing = true;
    private bool _pendingRefreshFlag = true;
    public List<Point> Points { get; init; } = [];
    public InterpolationType InterpolationType { get; init; }
    public double Duration { get; init; }
    public bool IsLooping { get; init; }
    public bool SyncOnEnd { get; init; } = true;
    private (double Left, double Width, double Right) Viewport => (0, Duration, Duration);
    public double Time { get; private set; }
}
internal sealed partial class LoopKernel(KeyframeCollection keys) : ProviderKernel
{
    private double _time = keys[0].Position;
    private readonly double _scriptStart = keys[0].Position;
    private readonly double _scriptEnd = keys[^1].Position;
    private int _scriptIndex = -1;
    private LoopResource Script { get; } = new(keys);
    public InterpolationType InterpolationType { get; init; }
    private sealed record LoopResource(KeyframeCollection Keyframes);
}
internal sealed class MotionSettings
{
    public string? SelectedMotionProvider { get; init; }
    public bool BypassMotionProvider { get; } = false;
    public bool BypassScript { get; } = false;
    public bool UpdateMotionProviderWhenPaused { get; init; }
    public bool UpdateMotionProviderWithoutScript { get; init; }
    public string? UpdateMotionProviderWithAxis { get; init; }
    public bool MotionProviderFillGaps { get; init; }
    public double MotionProviderMinimumGapDuration { get; init; }
    public double MotionProviderBlend { get; init; }
    public bool MotionProviderSpeedLimitWithAxis { get; init; }
    public bool AutoHomeEnabled { get; init; }
    public bool AutoHomeInsideScript { get; init; }
    public double AutoHomeDelay { get; init; }
    public double AutoHomeDuration { get; init; }
    public double AutoHomeTargetValue { get; init; }
}
internal sealed record AxisId(string Name, double DefaultValue);
internal sealed class AxisState
{
    public bool IsDirty { get; set; }
    public bool IsAutoHoming { get; set; }
    public double AutoHomeTime { get; set; }
    public double AutoHomeStartValue { get; set; } = double.NaN;
    public double SyncTime { get; set; }
    public double Speed { get; set; } = double.NaN;
}
internal sealed class MotionContext
{
    public double Value { get; set; } = double.NaN;
    public double LastValue { get; init; } = double.NaN;
    public double ScriptValue { get; init; } = double.NaN;
    public double MotionProviderValue { get; set; } = double.NaN;
    public double TransitionValue => double.NaN;
    public bool InsideScript { get; init; }
    public bool Invalid => !InsideScript;
    public int Index { get; init; } = int.MinValue;
    public int LastIndex { get; init; } = int.MinValue;
    public bool InsideGap { get; init; }
    public bool LastInsideGap { get; init; }
    public double LastMotionProviderValue { get; init; } = double.NaN;
    public bool IsAutoHoming { get; set; }
    public bool LastIsAutoHoming { get; init; }
    public double LastScriptValue { get; init; } = double.NaN;
    public bool IsScriptDirty => Changed(LastScriptValue, ScriptValue);
    public bool IsTransitionDirty => false;
    public bool IsMotionProviderDirty => Changed(LastMotionProviderValue, MotionProviderValue);
    internal static bool Changed(double oldValue, double newValue) => Math.Abs(oldValue - newValue) > .000001
        || (double.IsFinite(oldValue) ^ double.IsFinite(newValue));
}
internal sealed partial class LegacyEvaluation(ProviderKernel kernel, double syncDuration = 0)
{
    private readonly Cache MotionProviderManager = new(kernel);
    private readonly AxisState state = new();
    private readonly Timing SyncSettings = new(syncDuration);
    private sealed record Timing(double Duration);
    public bool SyncActive => state.SyncTime > 0;
    private readonly Dictionary<string, AxisState> AxisStates = new() { ["L0"] = new() };
    private readonly Dictionary<AxisId, KeyframeCollection> AxisKeyframes = new();
    private MotionContext _previous = new();
    private bool IsPlaying;
    private int _gapSync;
    public int UpdateCount => MotionProviderManager.Count;
    public int SyncRequests => _gapSync + kernel.SyncRequests;
    private void ResetSyncNoLock(AxisState target)
    {
        _gapSync++;
        target.SyncTime = SyncSettings.Duration;
    }

    public MotionContext Step(string name, double defaultValue, double position, double delta, bool playing,
        KeyframeCollection? track, MotionSettings settings)
    {
        var axis = new AxisId(name, defaultValue);
        IsPlaying = playing;
        if (track is not null) AxisKeyframes[axis] = track;
        var index = track is null ? int.MinValue : track.AdvanceIndex(track.SearchForIndexBefore(position), position);
        var inside = track is not null && index >= 0 && index + 1 < track.Count;
        var context = new MotionContext
        {
            Index = index, LastIndex = _previous.Index, InsideScript = inside,
            InsideGap = inside && track!.IsGap(index), LastInsideGap = _previous.InsideGap,
            Value = _previous.Value, LastValue = _previous.Value, LastMotionProviderValue = _previous.MotionProviderValue,
            LastScriptValue = _previous.ScriptValue, LastIsAutoHoming = _previous.IsAutoHoming,
            ScriptValue = inside ? MathUtils.Clamp01(track!.Interpolate(index, position, InterpolationType.Linear)) : double.NaN
        };
        Evaluate(axis, settings, context, delta);
        return _previous = context;
    }

    public void SetLinked(double next, double previous, double delta, bool home)
    {
        var input = AxisStates["L0"];
        input.IsDirty = MotionContext.Changed(previous, next);
        input.IsAutoHoming = home;
        if (double.IsFinite(previous) && double.IsFinite(next)) input.Speed = (previous - next) / delta;
    }
    private sealed class Cache(ProviderKernel provider)
    {
        private double _sample = double.NaN;
        public int Count { get; private set; }
        public int SyncRequests => provider.SyncRequests;
        public void Update(AxisId axis, string name, double delta)
        {
            provider.Update(delta);
            _sample = provider.Value;
            Count++;
        }
        public double GetValue(AxisId axis) => _sample;
    }
}
