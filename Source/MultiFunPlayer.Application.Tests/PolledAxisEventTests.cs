using MultiFunPlayer.Common;

namespace MultiFunPlayer.Application.Tests;

public sealed class PolledAxisEventTests
{
    [Fact]
    public void Route_reports_next_keyframe_and_whole_duration_only_when_index_changes()
    {
        DeviceAxis.InitializeDefaults();
        var route = new RoutePlaybackSession { CapturePolledAxisEvents = true, Sync = new(DurationSeconds: 0) };
        var tracks = new Dictionary<string, KeyframeCollection> { ["L0"] = [new(1, .2), new(1.5, .9), new(1.75, .1)] };
        var axes = new Dictionary<string, AxisConfiguration> {
            ["L0"] = new("L0", Minimum: .2, Maximum: .3)
                { Playback = new(ScriptInvert: true, ScriptScale: .1) }
        };
        OutputFrame At(double second, int ms, long revision = 0)
            => route.Step("script", TimeSpan.FromSeconds(second), TimeSpan.FromMilliseconds(ms), true, 2, tracks, axes, revision);

        var before = Assert.Single(At(.99, 0).PolledAxisEvents!);
        Assert.Equal(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .2, null), before);
        var entered = At(1.01, 10);
        Assert.Equal(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .9, .5), Assert.Single(entered.PolledAxisEvents!));
        Assert.InRange(entered.Values["L0"], .2, .3); // The raw event is not the mapped fixed frame.
        Assert.Empty(At(1.03, 20).PolledAxisEvents!);
        var sameSegmentSeek = At(1.25, 30, 1);
        Assert.True(sameSegmentSeek.StartsNewTimeline);
        Assert.Empty(sameSegmentSeek.PolledAxisEvents!);
        Assert.Equal(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .1, .25),
            Assert.Single(At(1.51, 40, 2).PolledAxisEvents!));
        Assert.Equal(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .9, .5),
            Assert.Single(At(1.1, 50, 3).PolledAxisEvents!));
        Assert.Equal(new PolledAxisEvent("L0", PolledAxisEventKind.Script, null, null),
            Assert.Single(At(1.8, 60, 4).PolledAxisEvents!));
        route.CapturePolledAxisEvents = false;
        Assert.Null(At(1.1, 70, 5).PolledAxisEvents);
    }

    [Fact]
    public void Polled_script_speed_limit_changes_target_without_shortening_duration()
    {
        DeviceAxis.InitializeDefaults();
        var route = new RoutePlaybackSession { CapturePolledAxisEvents = true, Sync = new(DurationSeconds: 0) };
        var tracks = new Dictionary<string, KeyframeCollection> { ["L0"] = [new(1, .2), new(1.5, .9), new(1.75, .1)] };
        var axes = new Dictionary<string, AxisConfiguration> {
            ["L0"] = new("L0") { Playback = new(SpeedLimitEnabled: true, SpeedLimitUnitsPerSecond: .4) }
        };
        OutputFrame At(double second, int ms) => route.Step("script", TimeSpan.FromSeconds(second),
            TimeSpan.FromMilliseconds(ms), true, 1, tracks, axes);
        var result = Assert.Single(At(1.01, 0).PolledAxisEvents!);
        Assert.Equal(PolledAxisEventKind.SpeedLimitedScript, result.Kind);
        Assert.Equal(.4, result.TargetValue!.Value, 12);
        Assert.Equal(.5, result.DurationSeconds);
        var reverse = Assert.Single(At(1.51, 500).PolledAxisEvents!);
        Assert.Equal(.8, reverse.TargetValue!.Value, 12);
        Assert.Equal(.25, reverse.DurationSeconds);
    }

    [Fact]
    public void Auto_home_start_takes_priority_over_same_tick_index_change()
    {
        DeviceAxis.InitializeDefaults();
        var route = new RoutePlaybackSession { CapturePolledAxisEvents = true, Sync = new(DurationSeconds: 0) };
        var tracks = new Dictionary<string, KeyframeCollection> { ["L0"] = [new(0, .8), new(1, .8), new(2, .8)] };
        var axes = new Dictionary<string, AxisConfiguration> {
            ["L0"] = new("L0") { Playback = new(AutoHomeEnabled: true, AutoHomeInsideScript: true,
                AutoHomeDelay: 0, AutoHomeDuration: .375, AutoHomeTarget: .35) }
        };
        OutputFrame At(double second, int ms) => route.Step("script", TimeSpan.FromSeconds(second),
            TimeSpan.FromMilliseconds(ms), true, 1, tracks, axes);
        Assert.Equal(PolledAxisEventKind.Script, Assert.Single(At(.99, 0).PolledAxisEvents!).Kind);
        Assert.Equal(new PolledAxisEvent("L0", PolledAxisEventKind.AutoHome, .35, .375),
            Assert.Single(At(1.01, 20).PolledAxisEvents!));
        Assert.Empty(At(1.02, 30).PolledAxisEvents!);
    }
}
