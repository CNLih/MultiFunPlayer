extern alias frozenCore;
using System.Text.Json;
using MultiFunPlayer.Application;
using Axis = frozenCore::MultiFunPlayer.Common.DeviceAxis;
using Curve = frozenCore::MultiFunPlayer.Common.KeyframeCollection;
using Key = frozenCore::MultiFunPlayer.Common.Keyframe;
using Interpolation = frozenCore::MultiFunPlayer.Common.InterpolationType;

Axis.InitializeDefaults();
var configurations = new Dictionary<string, AxisConfiguration> { ["L0"] = new("L0", Interpolation: Interpolation.Linear) };
foreach (var scenario in new[] { "start", "end", "play-pause", "repeat-seek", "script-replacement" })
foreach (var enabled in new[] { false, true })
foreach (var duration in new[] { 0, .035, 4 })
{
    var sync = new PlaybackSyncOptions(DurationSeconds: duration,
        SyncOnScriptStart: scenario == "start" && enabled, SyncOnScriptEnd: scenario == "end" && enabled,
        SyncOnPlayPause: scenario == "play-pause" && enabled, SyncOnSeek: scenario == "repeat-seek" && enabled,
        SyncOnAutoHomeStartEnd: false);
    // Historical candidates lack the option. Keep the same fixture usable on them.
    typeof(PlaybackSyncOptions).GetProperty("SyncOnScriptResourceChanged")?.SetValue(sync, enabled);
    var route = new RoutePlaybackSession { Sync = sync };
    var reference = new LegacySync(duration);
    var trackA = scenario switch {
        "start" => new Curve([new Key(.51, .8), new Key(20, .8)]),
        "end" => new Curve([new Key(0, .8), new Key(.51, .8)]),
        "repeat-seek" => new Curve([new Key(0, .2), new Key(.9, .2), new Key(1, .8), new Key(20, .8)]),
        _ => new Curve([new Key(0, .2), new Key(20, .2)]),
    };
    var trackB = new Curve([new Key(0, .8), new Key(20, .8)]);
    var a = new Dictionary<string, Curve> { ["L0"] = trackA };
    var b = new Dictionary<string, Curve> { ["L0"] = trackB };
    var positionMs = scenario == "repeat-seek" ? 800 : 500;
    var playing = true;
    var switched = false;
    long seekRevision = 0;
    const int ticks = 4102;
    for (var tick = 0; tick < ticks; tick++)
    {
        if (playing && tick > 0) positionMs++;
        var trigger = false;
        if (scenario is "start" or "end" && tick == 10) trigger = true;
        if (scenario == "play-pause" && tick is 10 or 30)
        {
            trigger = true;
            playing = !playing;
        }
        if (scenario == "repeat-seek" && tick is 10 or 30)
        {
            trigger = true;
            positionMs = tick == 10 ? 1100 : 820;
            seekRevision++;
        }
        if (scenario == "script-replacement" && tick == 10) { switched = true; trigger = true; }
        if (enabled && trigger) reference.Trigger();
        double? raw = scenario switch {
            "start" => positionMs >= 510 ? .8 : null,
            "end" => positionMs >= 510 ? null : .8,
            "repeat-seek" => positionMs <= 900 ? .2 : positionMs >= 1000 ? .8 : .2 + .6 * (positionMs - 900) / 100,
            _ => switched ? .8 : .2,
        };
        var expected = reference.Step(raw, tick == 0 ? 0 : .001);
        route.Step(switched ? "b" : "a", TimeSpan.FromMilliseconds(positionMs), TimeSpan.FromMilliseconds(tick),
            playing, 1, switched ? b : a, configurations, out var axes, seekRevision);
        var sample = axes["L0"];
        Console.WriteLine(JsonSerializer.Serialize(new { scenario, enabled, duration, tick, positionMs, playing, trigger,
            referenceRaw = raw, candidateRaw = sample.RawScriptValue, reference = expected,
            candidate = sample.Value, referenceSync = reference.Active, candidateSync = sample.SyncActive }));
    }
}
