extern alias frozenCore;
using System.Text.Json;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using CandidateAxis = frozenCore::MultiFunPlayer.Common.DeviceAxis;
using CandidateInterpolation = frozenCore::MultiFunPlayer.Common.InterpolationType;
using CandidateKeyframe = frozenCore::MultiFunPlayer.Common.Keyframe;
using CandidateTrack = frozenCore::MultiFunPlayer.Common.KeyframeCollection;

CandidateAxis.InitializeDefaults();
var curves = new Dictionary<string, (double X, double Y)[]>
{
    ["two-points"] = [(0.4, 0.1), (1.6, 0.9)],
    ["flat"] = [(0.4, 0.4), (0.8, 0.4), (1.2, 0.4), (1.6, 0.4)],
    ["irregular"] = [(0.4, 0.1), (0.45, 0.95), (1.0, 0.3), (1.1, 0.8), (1.6, 0.2)],
    ["corners"] = [(0.4, 0), (0.6, 0), (0.85, 1), (1.1, 1), (1.6, 0)],
    ["unsorted-duplicate"] = [(1.6, 0), (0.4, 1), (0.9, 0.5), (0.9, 0.95), (1.2, 0.6)],
};
var offsets = new[] { -.25, 0, .25 };
foreach (var (id, points) in curves)
foreach (var mode in Enum.GetValues<InterpolationType>())
{
    var legacy = new KeyframeCollection(points.Select(p => new Keyframe(p.X, p.Y)));
    var track = new CandidateTrack(points.Select(p => new CandidateKeyframe(p.X, p.Y)));
    var converted = Enum.Parse<CandidateInterpolation>(mode.ToString());
    // Direct interpolation evidence, including one-sided endpoint extrapolation.
    for (var segment = 0; segment < legacy.Count - 1; segment++)
    for (var step = 0; step <= 64; step++)
    {
        var pos = legacy[segment].Position + (legacy[segment + 1].Position - legacy[segment].Position) * step / 64;
        Write(new { stage = "kernel", id, mode = mode.ToString(), segment, step, pos,
            reference = legacy.Interpolate(segment, pos, mode), candidate = track.Interpolate(segment, pos, converted) });
    }
    // Independent original interpolation kernel plus the original WPF
    // pre-output x offset, clamps, center scaling and script inversion.
    foreach (var globalOffset in offsets)
    foreach (var axisOffset in offsets)
    foreach (var scale in new[] { 0d, 1d, 1.5 })
    foreach (var invert in new[] { false, true })
    {
        var route = new RoutePlaybackSession { Sync = new(DurationSeconds: 0, GlobalOffsetSeconds: globalOffset) };
        var config = new AxisConfiguration("L0", Interpolation: converted)
        {
            Playback = new(ScriptInvert: invert, ScriptScale: scale, TimeOffsetSeconds: axisOffset)
        };
        Dictionary<string, AxisConfiguration> configurations = new() { ["L0"] = config };
        Dictionary<string, CandidateTrack> tracks = new() { ["L0"] = track };
        var grid = Enumerable.Range(0, 101).Select(i => i * 20)
            .Concat(legacy.SelectMany(point => new[] { -1, 0, 1 }
                .Select(delta => (int)Math.Round((point.Position + globalOffset + axisOffset) * 1000) + delta)))
            .Where(ms => ms >= 0).Distinct().Order().ToArray();
        double? lastLegacyValue = null;
        for (var offset = 0; offset < grid.Length; offset++)
        {
            var media = TimeSpan.FromMilliseconds(grid[offset]);
            var x = media.TotalSeconds - globalOffset - axisOffset;
            var segment = legacy.AdvanceIndex(legacy.SearchForIndexBefore(x), x);
            double? raw = segment >= 0 && segment + 1 < legacy.Count
                ? MathUtils.Clamp01(legacy.Interpolate(segment, x, mode)) : null;
            double? expected = raw is { } value ? MathUtils.Clamp01(.5 + (value - .5) * scale) : null;
            if (invert && expected.HasValue) expected = 1 - expected.Value;
            // Original ScriptViewModel.CalculateFinalValue seeds from LastValue;
            // without home/motion/sync it retains the previous valid position.
            lastLegacyValue = expected ?? lastLegacyValue;
            var frame = route.Step(id, media, TimeSpan.FromMilliseconds(offset), true, 1, tracks, configurations, out var samples);
            var sample = samples["L0"];
            Write(new { stage = "routed", id, mode = mode.ToString(), mediaMs = grid[offset], globalOffset,
                axisOffset, scale, invert, reference = raw, candidate = sample.RawScriptValue, referenceFinal = lastLegacyValue,
                candidateFinal = frame.Values.TryGetValue("L0", out var final) ? (double?)final : null });
        }
    }
}

static void Write(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
