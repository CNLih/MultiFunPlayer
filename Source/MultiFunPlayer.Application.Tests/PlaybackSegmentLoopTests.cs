using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Script;

namespace MultiFunPlayer.Application.Tests;

public sealed class PlaybackSegmentLoopTests
{
    [Fact]
    public void Desktop_boundary_edits_seek_only_after_valid_pair_and_clear_opposite_endpoint()
    {
        var loop = new PlaybackSegmentLoop();
        Assert.Null(loop.SetStart(2, 8));
        Assert.Equal(TimeSpan.FromSeconds(2), loop.SetEnd(4, 8));
        Assert.Null(loop.SetStart(4, 8));
        Assert.Null(loop.EndSeconds);
        Assert.Null(loop.SetEnd(2, 8));
        Assert.Null(loop.StartSeconds);
        Assert.Equal(2, loop.EndSeconds);
        Assert.Null(loop.SetStart(double.NaN, 8));
        Assert.False(loop.IsActive);
        Assert.Equal(TimeSpan.Zero, loop.Set(-.25, 2, 8));
        Assert.Null(loop.Set(1, 2, double.NaN));
        Assert.True(loop.IsActive);
    }

    [Fact]
    public void Desktop_seek_drops_segment_at_the_inclusive_one_second_margin()
    {
        var loop = new PlaybackSegmentLoop();
        loop.Set(2, 3, 8);
        loop.OnExplicitSeek(1.001);
        loop.OnExplicitSeek(3.999);
        Assert.True(loop.IsActive);
        loop.OnExplicitSeek(4);
        Assert.False(loop.IsActive);
        loop.Set(2, 3, 8);
        loop.OnExplicitSeek(1);
        Assert.False(loop.IsActive);
    }

    [Fact]
    public void Segment_check_preserves_phase_during_edits_and_does_not_trigger_early()
    {
        var loop = new PlaybackSegmentLoop();
        Assert.Null(loop.Advance(.075, 0, 8));
        loop.Set(2, 3, 8);
        Assert.Null(loop.Advance(.0251, 2.999, 8));
        Assert.Null(loop.Advance(.025, 3, 8));
        Assert.Null(loop.Advance(-10, 3, 8));
        Assert.Equal(TimeSpan.FromSeconds(2), loop.Advance(.0751, 3, 8));
        loop.Clear();
        Assert.Null(loop.Advance(.2, 3, 8));
    }

    [Fact]
    public void Chapter_prefers_actual_intersection_before_epsilon_and_uses_effective_axis()
    {
        DeviceAxis.InitializeDefaults();
        AxisScript[] tracks = [new("L0", Resource(new("one", 1, 2), new("two", 2.5, 3.5))),
            new("R0", Resource(new Chapter("roll", .99, 3.25)))];
        var configs = new Dictionary<string, AxisConfiguration>();
        Assert.Equal("two", ScriptNavigation.FindCurrentChapter(2.65, tracks, configs)?.Name);
        Assert.Equal("one", ScriptNavigation.FindCurrentChapter(.25, tracks, configs)?.Name);
        Assert.Equal("roll", ScriptNavigation.FindCurrentChapter(2.65, tracks, configs, ["L0"])?.Name);
        Assert.Null(ScriptNavigation.FindCurrentChapter(4.6, tracks, configs));
    }

    private static ScriptResource Resource(params Chapter[] chapters)
        => new("test", "fixture", new KeyframeCollection([new(0, .2), new(1, .8)]), new(chapters), new BookmarkCollection());
}
