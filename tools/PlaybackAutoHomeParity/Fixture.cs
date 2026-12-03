extern alias frozenCore;
using System.Text.Json;
using MultiFunPlayer.Application;
using Axis = frozenCore::MultiFunPlayer.Common.DeviceAxis;
using Curve = frozenCore::MultiFunPlayer.Common.KeyframeCollection;
using Key = frozenCore::MultiFunPlayer.Common.Keyframe;
using Interpolation = frozenCore::MultiFunPlayer.Common.InterpolationType;

Axis.InitializeDefaults();
foreach (var axisName in new[] { "L0", "V0" })
foreach (var scenario in new[] { "cold-no-script", "after-script-end", "pause-resume", "playing-plateau", "remove-track" })
foreach (var format in new[] { "desktop-default", "zero-time", "delay-only", "disabled" })
foreach (var allowInside in new[] { false, true })
foreach (var syncWithHome in new[] { false, true })
{
    // From the fixed Windows AxisSettings constructor and standard-axis definitions.
    var axisDefault = axisName == "V0" ? 0d : .5;
    (double delay, double length, double target) = format switch {
        "zero-time" => (0, 0, .3), "delay-only" => (.04, 0, .35),
        _ => axisName == "V0" ? (0, 1, axisDefault) : (5, 3, axisDefault),
    };
    var enabled = format != "disabled";
    var options = format is "desktop-default" or "disabled" ? PlaybackAxisOptions.Desktop(Axis.Parse(axisName)) : new();
    options = options with {
        AutoHomeEnabled = enabled, AutoHomeInsideScript = allowInside,
        AutoHomeDelay = format == "desktop-default" ? options.AutoHomeDelay : delay,
        AutoHomeDuration = format == "desktop-default" ? options.AutoHomeDuration : length,
        AutoHomeTarget = format == "desktop-default" ? options.AutoHomeTarget : target,
    };
    var configurations = new Dictionary<string, AxisConfiguration> {
        [axisName] = new(axisName, Interpolation: Interpolation.Linear) { Playback = options }
    };
    var route = new RoutePlaybackSession { Sync = new(DurationSeconds: 4, SyncOnScriptStart: false,
        SyncOnScriptEnd: scenario == "after-script-end", SyncOnPlayPause: true, SyncOnSeek: false, SyncOnAutoHomeStartEnd: syncWithHome) };
    var detachProperty = typeof(RoutePlaybackSession).GetProperty("DetachedScriptAxes");
    typeof(PlaybackSyncOptions).GetProperty("SyncOnScriptResourceChanged")?.SetValue(route.Sync, false);
    var reference = new LegacySync(4);
    var tracks = new Dictionary<string, Curve> { [axisName] = new([new Key(0, .8), new Key(scenario == "after-script-end" ? .2 : 20, .8)]) };
    var empty = new Dictionary<string, Curve>();
    var position = 110;
    var playing = true;
    for (var tick = 0; tick < 991; tick++)
    {
        if (playing && tick > 0) position += 10;
        if (scenario == "pause-resume" && tick is 10 or 860)
        {
            playing = !playing;
            reference.Trigger();
        }
        var hasTrack = scenario != "cold-no-script" && (scenario != "remove-track" || tick < 10);
        // On desktop the terminal index is installed by the script-end sync branch.
        // Exercise that default branch, otherwise the index remains at the last key.
        if (scenario == "after-script-end" && position == 200) reference.Trigger();
        var inside = hasTrack && (scenario != "after-script-end" || position < 200);
        double? raw = inside ? .8 : null;
        var expected = reference.StepAutoHome(raw, tick == 0 ? 0 : .01, axisDefault, playing, inside,
            enabled, delay, length, target, allowInside, syncWithHome);
        if (detachProperty is not null && scenario == "remove-track" && tick == 10)
            detachProperty.SetValue(route, new[] { axisName });
        route.Step("home", TimeSpan.FromMilliseconds(position), TimeSpan.FromMilliseconds(10 * tick),
            playing, 1, hasTrack || (detachProperty is not null && scenario == "remove-track") ? tracks : empty, configurations, out var samples);
        var sample = samples[axisName];
        Console.WriteLine(JsonSerializer.Serialize(new { scenario, axisName, format, allowInside, syncWithHome, tick, position,
            playing, hasTrack, referenceRaw = raw, candidateRaw = sample.RawScriptValue, reference = expected,
            candidate = sample.Value, referenceSync = reference.Active, candidateSync = sample.SyncActive,
            referenceHome = reference.AutoHoming, candidateHome = sample.AutoHomeActive }));
    }
}
