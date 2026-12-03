extern alias frozenCore;
using System.Text.Json;
using System.Windows;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using CandidateAxis = frozenCore::MultiFunPlayer.Common.DeviceAxis;
using CandidateTrack = frozenCore::MultiFunPlayer.Common.KeyframeCollection;
using CandidateFrame = frozenCore::MultiFunPlayer.Common.Keyframe;
using CandidateInterpolation = frozenCore::MultiFunPlayer.Common.InterpolationType;

CandidateAxis.InitializeDefaults();
var motions = new List<Motion>
{
    new("Random-default", new RandomKernel(659, 1, 1, 1) { Speed = .3 }, new(MotionProvider: "Random", MotionSeed: 659, MotionSpeed: .3)),
    new("Random-custom", new RandomKernel(7821, 3, .6, 1.7) { Speed = .82 }, new(MotionProvider: "Random", MotionSeed: 7821,
        MotionOctaves: 3, MotionPersistence: .6, MotionLacunarity: 1.7, MotionSpeed: .82)),
};
foreach (var type in Enum.GetValues<PatternType>())
    motions.Add(new($"Pattern-{type}", new PatternKernel { Pattern = type, Speed = 1.13 },
        new(MotionProvider: "Pattern", MotionPattern: type.ToString(), MotionSpeed: 1.13)));
foreach (var interp in Enum.GetValues<InterpolationType>())
{
    Point[] dots = [new(.17, .23), new(.66, .92)]; // Small tiled curve also covers edge neighbours for Makima.
    var mode = Enum.Parse<CandidateInterpolation>(interp.ToString());
    foreach (var looping in new[] { true, false })
        motions.Add(new($"Curve-{interp}-{looping}", new CurveKernel
        {
            Points = [.. dots], Duration = 1, IsLooping = looping, InterpolationType = interp
        }, new(MotionProvider: "CustomCurve", MotionCurvePoints: dots.Select(p => new MotionCurvePoint(p.X, p.Y)).ToArray(),
               MotionCurveDuration: 1, MotionCurveLooping: looping, MotionCurveInterpolation: mode)));
    (double At, double Value)[] loop = [(0.2, .25), (.35, .75), (.65, .41), (1.1, .84)];
    motions.Add(new($"Loop-{interp}", new LoopKernel(OldTrack(loop)) { InterpolationType = interp },
        new(MotionProvider: "LoopingScript", MotionLoopKeyframes: NewTrack(loop), MotionLoopInterpolation: mode)));
}

(double At, double Value)[] clip = [(0, .21), (.5, .4), (1.5, .4), (2.7, .86), (4.8, .22)];
// The previous linked value pauses for a long flat segment. A scriptless
// rotation must not advance during this window, or while playback is paused.
(double At, double Value)[] link = [(0, .32), (.7, .55), (1.7, .55), (3.6, .59), (5.3, .15)];
foreach (var motion in motions)
    Replay(motion, "generator", null, null, mix: 1);
foreach (var blend in new[] { 0d, .5, 1d })
foreach (var whenPaused in new[] { false, true })
    Replay(Pattern(), $"blend-{blend}-{whenPaused}", clip, null, blend, whenPaused);
foreach (var limit in new[] { false, true })
foreach (var axis in new[] { "R0", "R1", "R2" })
{
    var opts = PlaybackAxisOptions.Desktop(CandidateAxis.Parse(axis)) with { AutoHomeEnabled = false };
    Replay(new Motion("Random-desktop", new RandomKernel(opts.MotionSeed, 1, 1, 1) { Speed = .3 }, opts),
        $"linked-{limit}", null, link, 1, limit: limit, axis: axis);
}
foreach (var threshold in new[] { .8, 1d, 1.2 })
    Replay(Pattern(), $"gap-{threshold}", clip, null, mix: 0, threshold: threshold);
Replay(Pattern(), "outside-disabled", clip, null, mix: .5, noScript: false);

(double At, double Value)[] longClip = [.. clip, (20, .58)];
foreach (var duration in new[] { .22, 4d })
{
    foreach (var threshold in new[] { .8, 1d, 1.2 })
        Replay(Pattern(), $"gap-sync-{duration}-{threshold}", longClip, null, mix: 0, threshold: threshold, sync: duration);
    foreach (var onEnd in new[] { false, true })
    {
        Point[] dots = [new(.12, .45), new(.42, .82)];
        Replay(new Motion("Curve-Linear-End", new CurveKernel { Points = [.. dots], Duration = 1, SyncOnEnd = onEnd },
            new(MotionProvider: "CustomCurve", MotionCurveDuration: 1, MotionCurveLooping: false,
                MotionCurveSyncOnEnd: onEnd, MotionCurvePoints: dots.Select(p => new MotionCurvePoint(p.X, p.Y)).ToArray())),
            $"curve-end-sync-{duration}-{onEnd}", longClip, null, mix: 1, sync: duration, noScript: false);
    }
}
foreach (var limit in new[] { false, true })
    Replay(new Motion("Random-linked-home", new RandomKernel(659, 1, 1, 1) { Speed = .3 },
        new(MotionProvider: "Random", MotionSeed: 659, MotionSpeed: .3)), $"linked-home-{limit}", null, link,
        1, limit: limit, linkedHome: true);

static Motion Pattern() => new("Pattern-Triangle", new PatternKernel(), new(MotionProvider: "Pattern"));
static KeyframeCollection OldTrack((double At, double Value)[] points) => new(points.Select(x => new Keyframe(x.At, x.Value)));
static CandidateTrack NewTrack((double At, double Value)[] points) => new(points.Select(x => new CandidateFrame(x.At, x.Value)));

static void Replay(Motion motion, string fixture, (double At, double Value)[]? clip,
    (double At, double Value)[]? linked, double mix, bool whenPaused = false, bool limit = false,
    string axis = "R0", double? threshold = null, bool noScript = true, double sync = 0, bool linkedHome = false)
{
    var opts = motion.Options with {
        MotionMinimum = .18, MotionMaximum = .82, MotionProviderBlend = mix, MotionProviderWhenPaused = whenPaused,
        MotionProviderWithoutScript = noScript, MotionProviderWithAxis = linked is null ? null : "L0",
        MotionProviderSpeedLimitWithAxis = limit, MotionProviderFillGaps = threshold.HasValue,
        MotionProviderMinimumGapDuration = threshold ?? 5
    };
    motion.Kernel.Minimum = opts.MotionMinimum;
    motion.Kernel.Maximum = opts.MotionMaximum;
    var oldTrack = clip is null ? null : OldTrack(clip);
    var oldLink = linked is null ? null : OldTrack(linked);
    var tracks = new Dictionary<string, CandidateTrack>();
    if (clip is not null) tracks[axis] = NewTrack(clip);
    if (linked is not null) tracks["L0"] = NewTrack(linked);
    var homeSettings = new MotionSettings { AutoHomeEnabled = linkedHome, AutoHomeDuration = .25,
        AutoHomeDelay = .12, AutoHomeTargetValue = .75 };
    var cfg = new Dictionary<string, AxisConfiguration>
    {
        [axis] = new(axis, Interpolation: CandidateInterpolation.Linear) { Playback = opts },
        ["L0"] = new("L0", Interpolation: CandidateInterpolation.Linear) {
            Playback = new(AutoHomeEnabled: linkedHome, AutoHomeDelay: homeSettings.AutoHomeDelay,
                AutoHomeDuration: homeSettings.AutoHomeDuration, AutoHomeTarget: homeSettings.AutoHomeTargetValue) },
    };
    var candidate = new PlaybackSession { Sync = new(DurationSeconds: sync, SyncOnScriptStart: false,
        SyncOnScriptEnd: sync == 0) };
    var legacy = new LegacyEvaluation(motion.Kernel, sync);
    var linkModel = new LegacyEvaluation(new PatternKernel());
    var settings = new MotionSettings {
        SelectedMotionProvider = motion.Name, MotionProviderBlend = mix, UpdateMotionProviderWhenPaused = whenPaused,
        UpdateMotionProviderWithoutScript = noScript, UpdateMotionProviderWithAxis = opts.MotionProviderWithAxis,
        MotionProviderSpeedLimitWithAxis = limit, MotionProviderFillGaps = threshold.HasValue,
        MotionProviderMinimumGapDuration = opts.MotionProviderMinimumGapDuration
    };
    var input = double.NaN;
    var positionMs = -210;
    int[] interval = [7, 11, 19, 31, 55, 3, 9, 100, 5];
    for (var tick = 0; tick < 420; tick++)
    {
        var ms = interval[tick % interval.Length];
        var delta = ms / 1000d;
        var enabled = tick is not (>= 24 and < 56 or >= 120 and < 172);
        if (enabled) positionMs += ms;
        var position = positionMs / 1000d;
        var desktop = legacy.Step(axis, CandidateAxis.Parse(axis).DefaultValue, position, delta, enabled, oldTrack, settings);
        var samples = candidate.Step(position, delta, enabled, tracks, cfg);
        var received = samples[axis];
        var referenceLinkedHome = false;
        if (oldLink is not null)
        {
            var source = linkModel.Step("L0", .5, position, delta, enabled, oldLink, homeSettings);
            legacy.SetLinked(source.Value, input, delta, source.IsAutoHoming);
            input = source.Value;
            referenceLinkedHome = source.IsAutoHoming;
        }
        Console.WriteLine(JsonSerializer.Serialize(new {
            motion = motion.Name, fixture, axis, tick, positionMs, delta, playing = enabled,
            reference = Nullable(desktop.Value), candidate = received.Value,
            referenceRaw = Nullable(desktop.ScriptValue), candidateRaw = received.RawScriptValue,
            referenceInside = desktop.InsideScript, candidateInside = received.InsideScript,
            referenceProviderUpdates = legacy.UpdateCount, referenceSyncRequests = legacy.SyncRequests,
            referenceSync = legacy.SyncActive, candidateSync = received.SyncActive,
            referenceLinkedHome, candidateLinkedHome = samples["L0"].AutoHomeActive,
        }));
    }
}
static double? Nullable(double value) => double.IsFinite(value) ? value : null;
internal sealed record Motion(string Name, ProviderKernel Kernel, PlaybackAxisOptions Options);
