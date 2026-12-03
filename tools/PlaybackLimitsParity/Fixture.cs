extern alias frozenCore;
using System.Text.Json;
using System.Windows;
using MultiFunPlayer.Application;
using CandidateAxis = frozenCore::MultiFunPlayer.Common.DeviceAxis;
using CandidateInterpolation = frozenCore::MultiFunPlayer.Common.InterpolationType;
using CandidateKeyframe = frozenCore::MultiFunPlayer.Common.Keyframe;
using CandidateTrack = frozenCore::MultiFunPlayer.Common.KeyframeCollection;

CandidateAxis.InitializeDefaults();
var irregular = new[] { 1, 7, 10, 33, 80, 4, 200, 12, 20, 1, 7, 10 };
var inputs = new[] { .25, .26, .575, .90, .10, .95, .25, .60, .70, 1, 0, .91 };
var scripted = new[] { .1, .9, .2, .8, .05, .6, .15, .95, .2, .85, .3, .5 };
foreach (var dependency in new[] { "none", "constant", "varying", "unavailable" })
foreach (var mode in Enum.GetValues<SmartLimitMode>())
foreach (var limit in new[] { false, true })
foreach (var nameOrder in new[] { false, true })
foreach (var custom in new[] { false, true })
{
    if (custom && dependency is ("none" or "unavailable")) continue;
    var controlledAxis = nameOrder ? "R0" : "L0";
    var inputAxis = nameOrder ? "L0" : "R0";
    var settings = new FixtureSettings(dependency == "none" ? null : inputAxis,
        custom ? [new(0, 100), new(25, 50), new(90, 5), new(100, 0)] : [new(25, 100), new(90, 0)],
        mode, .4, limit, 1.25);
    var playback = new PlaybackAxisOptions(SpeedLimitEnabled: limit, SpeedLimitUnitsPerSecond: settings.SpeedLimitUnitsPerSecond,
        SmartLimitInputAxis: settings.SmartLimitInputAxis, SmartLimitMode: mode.ToString(), SmartLimitTarget: settings.SmartLimitTargetValue);
    // Keep this harness reproducible on pre-fix DLLs without the curve API.
    var curveProperty = typeof(PlaybackAxisOptions).GetProperty("SmartLimitPoints");
    if (custom && curveProperty is not null)
    {
        var pointType = curveProperty.PropertyType.GetGenericArguments()[0];
        var points = Array.CreateInstance(pointType, settings.SmartLimitPoints.Count);
        for (var index = 0; index < points.Length; index++)
            points.SetValue(Activator.CreateInstance(pointType, settings.SmartLimitPoints[index].X, settings.SmartLimitPoints[index].Y), index);
        curveProperty.SetValue(playback, points);
    }
    var configs = new Dictionary<string, AxisConfiguration> {
        [controlledAxis] = new(controlledAxis, Interpolation: CandidateInterpolation.Linear) { Playback = playback },
        [inputAxis] = new(inputAxis, Interpolation: CandidateInterpolation.Linear),
    };
    var tracks = new Dictionary<string, CandidateTrack> { [controlledAxis] = Track(scripted) };
    var inputValues = dependency == "constant" ? Enumerable.Repeat(.575, inputs.Length).ToArray() : inputs;
    if (dependency is "constant" or "varying") tracks[inputAxis] = Track(inputValues);
    var route = new RoutePlaybackSession { Sync = new(DurationSeconds: 0) };
    double legacyPrevious = double.NaN;
    double? candidatePrevious = null;
    var clock = TimeSpan.Zero;
    for (var tick = 0; tick < inputs.Length; tick++)
    {
        // Desktop ends updates for all axes only after their final calculations.
        var sourceValue = tick > 0 && tracks.ContainsKey(inputAxis) ? inputValues[tick - 1] : double.NaN;
        var elapsed = tick == 0 ? 0 : irregular[tick];
        clock += TimeSpan.FromMilliseconds(elapsed);
        var desktop = LegacyLimits.Evaluate(scripted[tick], legacyPrevious, sourceValue,
            elapsed / 1000d, settings);
        route.Step("limits", TimeSpan.FromMilliseconds(5 * tick), clock, true, 1, tracks, configs, out var samples);
        var candidate = samples[controlledAxis];
        Console.WriteLine(JsonSerializer.Serialize(new {
            dependency, mode = mode.ToString(), limit, controlledAxis, inputAxis, custom, tick, elapsed,
            candidateCurveApplied = custom && curveProperty is not null,
            raw = scripted[tick], candidateRaw = candidate.RawScriptValue,
            referenceInput = double.IsFinite(sourceValue) ? (double?)sourceValue : null,
            candidateInput = samples[inputAxis].Value,
            reference = desktop.Value, candidate = candidate.Value,
            referenceSmart = desktop.IsSmartLimited, candidateSmart = candidate.SmartLimited,
            referenceSpeed = desktop.IsSpeedLimited, candidateSpeed = candidate.SpeedLimited,
            capExceeded = limit && candidatePrevious is { } previous && candidate.Value is { } next
                && Math.Abs(next - previous) > settings.SpeedLimitUnitsPerSecond * elapsed / 1000d + 1e-10,
        }));
        legacyPrevious = desktop.Value;
        candidatePrevious = candidate.Value;
    }
}

static CandidateTrack Track(IReadOnlyList<double> values) => new(values.Select((v, i) => new CandidateKeyframe(i * .005, v))
    .Append(new CandidateKeyframe(values.Count * .005, values[^1])));

internal enum SmartLimitMode { Value, Speed }
internal sealed record FixtureSettings(string? SmartLimitInputAxis, IList<Point> SmartLimitPoints, SmartLimitMode SmartLimitMode,
    double SmartLimitTargetValue, bool SpeedLimitEnabled, double SpeedLimitUnitsPerSecond);
internal sealed record AxisState(double Value);
internal sealed class AxisContext(double value, double lastValue)
{
    public double Value { get; set; } = value;
    public double LastValue { get; } = lastValue;
    public bool IsSmartLimited { get; set; }
    public bool IsSpeedLimited { get; set; }
}
