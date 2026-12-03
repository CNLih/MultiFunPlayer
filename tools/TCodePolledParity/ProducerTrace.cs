extern alias frozenCore;
using System.Text.Json;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using CandidateAxis = frozenCore::MultiFunPlayer.Common.DeviceAxis;
using CandidateKeyframe = frozenCore::MultiFunPlayer.Common.Keyframe;
using CandidateTrack = frozenCore::MultiFunPlayer.Common.KeyframeCollection;

internal static class ProducerTrace
{
    internal static void Run()
    {
        CandidateAxis.InitializeDefaults();
        var active = new List<Keyframe> { new(1, .2), new(1.5, .9), new(1.75, .1) };
        var constant = new List<Keyframe> { new(0, .8), new(1, .8), new(2, .8) };
        foreach (var limit in new[] { (double?)null, .4 })
        {
            // Pair exact, externally declared legacy index transitions with the same virtual
            // route inputs. Neither expected target nor time is computed by the portable path.
            RunTimeline("keyframes", active, limit, false, [
                new("before", -.01, int.MinValue, -1, false, false, 0),
                new("enter", .01, -1, 0, false, false, 0),
                new("same-index", .03, 0, 0, false, false, 0),
                new("same-segment-seek", .25, 0, 0, false, false, 1),
                new("next-seek", .51, 0, 1, false, false, 2),
                new("backward-seek", .1, 1, 0, false, false, 3),
                new("after-end", .8, 0, int.MaxValue, false, false, 4),
            ], positionOrigin: 1);
        }
        RunTimeline("home-on-index-change", constant, null, true, [
            new("first-index", .99, int.MinValue, 0, false, false, 0),
            new("home-priority", 1.01, 0, 1, false, true, 0),
            new("continued-home", 1.02, 1, 1, true, true, 0),
        ], positionOrigin: 0);
    }

    private static void RunTimeline(string name, List<Keyframe> input, double? limit, bool autoHome,
        IReadOnlyList<Tick> ticks, double positionOrigin)
    {
        var route = new RoutePlaybackSession { Sync = new(DurationSeconds: 0), CapturePolledAxisEvents = true };
        var tracks = new Dictionary<string, CandidateTrack> {
            ["L0"] = new(input.Select(point => new CandidateKeyframe(point.Position, point.Value)))
        };
        var configs = new Dictionary<string, AxisConfiguration> {
            ["L0"] = new("L0", Minimum: .15, Maximum: .6) { Playback = new(
                AutoHomeEnabled: autoHome, AutoHomeDelay: 0, AutoHomeDuration: .375, AutoHomeTarget: .35,
                AutoHomeInsideScript: autoHome, SpeedLimitEnabled: limit.HasValue, SpeedLimitUnitsPerSecond: limit ?? 10) }
        };
        var ms = 0;
        foreach (var tick in ticks)
        {
            var old = LegacyEvents.Make(input, new(tick.Name, tick.Last, tick.Next, tick.WasHoming, tick.IsHoming, limit, null, null));
            var frame = route.Step("clip", TimeSpan.FromSeconds(positionOrigin + tick.Position), TimeSpan.FromMilliseconds(ms),
                true, 1, tracks, configs, tick.SeekRevision);
            var candidate = frame.PolledAxisEvents ?? throw new InvalidOperationException("missing opt-in events collection");
            Console.WriteLine(JsonSerializer.Serialize(new { name, limit, tick = tick.Name, frame.StartsNewTimeline,
                referenceKind = old switch { DeviceAxisSpeedLimitedScriptEvent => "SpeedLimitedScript",
                    DeviceAxisAutoHomeEvent => "AutoHome", DeviceAxisScriptEvent => "Script", _ => null },
                referenceTarget = Finite(old?.TargetValue), referenceDuration = Finite(old?.Duration),
                events = candidate.Select(e => new { e.Axis, kind = e.Kind.ToString(), e.TargetValue, e.DurationSeconds }) }));
            ms += 10;
        }
    }

    private static double? Finite(double? x) => x is { } value && double.IsFinite(value) ? value : null;
    private sealed record Tick(string Name, double Position, int Last, int Next, bool WasHoming, bool IsHoming, long SeekRevision);
}
