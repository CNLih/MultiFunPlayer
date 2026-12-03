using MultiFunPlayer.Common;

namespace MultiFunPlayer.Application.Tests;

public sealed partial class PlaybackSessionTests
{
    private static readonly IReadOnlyDictionary<string, KeyframeCollection> Tracks =
        new Dictionary<string, KeyframeCollection> { ["L0"] = [new(0, 0), new(10, 1)] };
    private static readonly IReadOnlyDictionary<string, AxisConfiguration> Axes =
        new Dictionary<string, AxisConfiguration> { ["L0"] = new("L0") };

    [Fact]
    public void Interleaved_routes_have_independent_elapsed_time_and_reconnect_state()
    {
        DeviceAxis.InitializeDefaults();
        var first = new RoutePlaybackSession();
        var second = new RoutePlaybackSession();
        Assert.Null(Step(first, 0, 0).IntervalMilliseconds);
        Assert.Null(Step(second, 2, 0).IntervalMilliseconds);
        Assert.Equal(10, Step(first, 0.01, 10).IntervalMilliseconds);
        Assert.Equal(20, Step(second, 2, 20, playing: false).IntervalMilliseconds);
        Assert.Equal(15, Step(first, 0.025, 25).IntervalMilliseconds);
        second.Reset();
        Assert.Null(Step(second, 3, 2000).IntervalMilliseconds);
        Assert.Equal(10, Step(first, 0.035, 35).IntervalMilliseconds);
    }

    [Fact]
    public void Paused_route_ticks_until_auto_home_finishes_then_becomes_idle()
    {
        DeviceAxis.InitializeDefaults();
        var route = new RoutePlaybackSession { Sync = new PlaybackSyncOptions(DurationSeconds: 0) };
        var axes = new Dictionary<string, AxisConfiguration>
        {
            ["L0"] = new("L0")
            {
                Playback = new PlaybackAxisOptions(AutoHomeEnabled: true, AutoHomeDelay: 0.25,
                    AutoHomeDuration: 0.5, AutoHomeTarget: 0.5)
            }
        };
        OutputFrame Tick(int ms, bool playing)
            => route.Step("script", TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(ms), playing, 1, Tracks, axes);
        Assert.Equal(0.8, Tick(0, true).Values["L0"], 6);
        Assert.Equal(0.8, Tick(10, false).Values["L0"], 6);
        Assert.True(route.NeedsTicks);
        Tick(210, false);
        Assert.InRange(Tick(410, false).Values["L0"], 0.51, 0.79);
        Tick(660, false);
        Assert.Equal(0.5, Tick(910, false).Values["L0"], 6);
        Assert.False(route.NeedsTicks);
    }

    [Fact]
    public void Explicit_seek_below_inference_threshold_restarts_sync_once()
    {
        DeviceAxis.InitializeDefaults();
        var route = new RoutePlaybackSession();
        OutputFrame Tick(double position, int ms, long revision, out IReadOnlyDictionary<string, PlaybackSample> samples)
            => route.Step("script", TimeSpan.FromSeconds(position), TimeSpan.FromMilliseconds(ms), false,
                1, Tracks, Axes, out samples, revision);

        Tick(5, 0, 0, out _);
        var ordinary = Tick(5.05, 10, 0, out var ordinarySamples);
        Assert.False(ordinary.StartsNewTimeline);
        Assert.False(ordinarySamples["L0"].SyncActive);
        var seek = Tick(5.10, 20, 1, out var seekSamples);
        Assert.True(seek.StartsNewTimeline);
        Assert.True(seekSamples["L0"].SyncActive);
        Assert.Equal(0.51, seekSamples["L0"].RawScriptValue!.Value, 8);
        Assert.InRange(seek.Values["L0"], 0.505, 0.506);
        Assert.False(Tick(5.10, 30, 1, out _).StartsNewTimeline);

        // Disabling SyncOnSeek changes motion, not the output queue boundary.
        route.Sync = new PlaybackSyncOptions(SyncOnSeek: false);
        route.Reset();
        Tick(5, 0, 1, out _);
        Assert.True(Tick(5.05, 10, 2, out var disabled).StartsNewTimeline);
        Assert.False(disabled["L0"].SyncActive);
    }

    [Fact]
    public void Track_replacement_drops_missing_axes_but_same_script_end_retains_position()
    {
        DeviceAxis.InitializeDefaults();
        var route = new RoutePlaybackSession { Sync = new(DurationSeconds: 0) };
        var axes = new Dictionary<string, AxisConfiguration> { ["L0"] = new("L0"), ["R2"] = new("R2") };
        var first = new Dictionary<string, KeyframeCollection>
        {
            ["L0"] = [new(0, .2), new(1, .2), new(2, .2), new(3, .2)],
            ["R2"] = [new(0, .7), new(3, .7)],
        };
        var last = route.Step("first", TimeSpan.FromSeconds(2.9), TimeSpan.Zero, true, 1, first, axes);
        Assert.Equal(.7, last.Values["R2"], 8);
        var end = route.Step("first", TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100), true, 1, first, axes);
        Assert.Equal(.7, end.Values["R2"], 8);
        var replacement = new Dictionary<string, KeyframeCollection> { ["L0"] = [new(0, .4), new(10, .4)] };
        var changed = route.Step("replacement", TimeSpan.FromSeconds(3.1), TimeSpan.FromMilliseconds(200), true, 1, replacement, axes);
        Assert.DoesNotContain("R2", changed.Values.Keys);
        Assert.Equal(.4, changed.Values["L0"], 8);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replacing_the_script_always_starts_a_timeline_but_blends_only_when_enabled(bool enabled)
    {
        DeviceAxis.InitializeDefaults();
        var route = new RoutePlaybackSession { Sync = new(SyncOnScriptResourceChanged: enabled) };
        Dictionary<string, KeyframeCollection> first = new() { ["L0"] = [new(0, .2), new(20, .2)] };
        Dictionary<string, KeyframeCollection> second = new() { ["L0"] = [new(0, .8), new(20, .8)] };
        route.Step("first", TimeSpan.FromSeconds(1), TimeSpan.Zero, true, 1, first, Axes);
        var frame = route.Step("second", TimeSpan.FromSeconds(1.01), TimeSpan.FromMilliseconds(10), true, 1,
            second, Axes, out var samples);
        Assert.True(frame.StartsNewTimeline);
        Assert.Equal(enabled, samples["L0"].SyncActive);
        Assert.Equal(.8, samples["L0"].RawScriptValue!.Value, 8);
        Assert.Equal(enabled ? .2 + .6 / 1024 : .8, frame.Values["L0"], 8);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Explicit_detach_homes_within_resource_but_drops_history_on_resource_change(bool changeMedia)
    {
        DeviceAxis.InitializeDefaults();
        var route = new RoutePlaybackSession { Sync = new(DurationSeconds: 0), MediaResourceIdentity = "one" };
        var tracks = new Dictionary<string, KeyframeCollection> { ["R0"] = [new(0, .8), new(10, .8)] };
        var axes = new Dictionary<string, AxisConfiguration> { ["R0"] = new("R0")
            { Playback = new(AutoHomeEnabled: true, AutoHomeDelay: 0, AutoHomeDuration: 0, AutoHomeTarget: .25) } };
        OutputFrame Tick(string resource, int ms) => route.Step(resource, TimeSpan.FromMilliseconds(1000 + ms),
            TimeSpan.FromMilliseconds(ms), true, 1, tracks, axes);
        Assert.Equal(.8, Tick("initial", 0).Values["R0"], 8);
        route.DetachedScriptAxes = ["R0"];
        Assert.True(Tick("initial", 10).StartsNewTimeline);
        Assert.Equal(.25, Tick("initial", 20).Values["R0"], 8);
        if (changeMedia) route.MediaResourceIdentity = "two";
        var changed = Tick(changeMedia ? "initial" : "next", 30);
        Assert.True(changed.StartsNewTimeline);
        Assert.DoesNotContain("R0", changed.Values.Keys);
    }

    private static OutputFrame Step(RoutePlaybackSession session, double position, double ms, bool playing = true)
        => session.Step("script", TimeSpan.FromSeconds(position), TimeSpan.FromMilliseconds(ms), playing, 1, Tracks, Axes);
}
