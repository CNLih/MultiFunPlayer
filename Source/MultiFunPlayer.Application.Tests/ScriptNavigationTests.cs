using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Script;

namespace MultiFunPlayer.Application.Tests;

public sealed class ScriptNavigationTests
{
    [Fact]
    public void Navigation_uses_desktop_tolerance_and_clamped_media_time()
    {
        DeviceAxis.InitializeDefaults();
        AxisScript[] tracks = [new("L0", Resource("stroke", 1.0, .85, 2.75, 4.25))];
        var configs = new Dictionary<string, AxisConfiguration>();
        double? Resolve(ScriptNavigationSelection request, double now = 0, double duration = 6.5)
            => ScriptNavigation.Resolve(request, now, duration, tracks, configs);
        Assert.Equal(2.75, Resolve(new(ScriptNavigationAction.BookmarkNext), 1.25));
        Assert.Equal(.85, Resolve(new(ScriptNavigationAction.BookmarkPrevious), 4.25));
        Assert.Equal(2.75, Resolve(new(ScriptNavigationAction.BookmarkName, "MARK-1")));
        Assert.Equal(1.0, Resolve(new(ScriptNavigationAction.ScriptStart)));
        Assert.Equal(6.5, Resolve(new(ScriptNavigationAction.ScriptStart, OffsetSeconds: 20)));
        Assert.Null(Resolve(new(ScriptNavigationAction.ScriptStart, OnlyWhenBefore: true), 2));
        Assert.Null(Resolve(new(ScriptNavigationAction.BookmarkName, "MARK-1"), duration: 0));
    }

    [Fact]
    public void Navigation_ignores_detached_axis_and_resolves_priority_link_like_playback()
    {
        DeviceAxis.InitializeDefaults();
        AxisScript[] tracks = [new("R0", Resource("roll", .25, 3.75)), new("L0", Resource("stroke", 1.2, 2.75))];
        var configs = new Dictionary<string, AxisConfiguration>();
        var select = new ScriptNavigationSelection(ScriptNavigationAction.BookmarkIndex, Index: 0);
        Assert.Equal(2.75, ScriptNavigation.Resolve(select, 0, 6, tracks, configs));
        Assert.Equal(3.75, ScriptNavigation.Resolve(select, 0, 6, tracks, configs, ["l0"]));
        Assert.Null(ScriptNavigation.Resolve(select, 0, 6, tracks, configs, ["l0", "r0"]));
        configs["L0"] = new("L0") { Playback = new(LinkAxis: "R0", LinkHasPriority: true) };
        Assert.Equal(3.75, ScriptNavigation.Resolve(select, 0, 6, tracks, configs));
        configs["R0"] = new("R0") { Playback = new(LinkAxis: "L0", LinkHasPriority: true) };
        Assert.Null(ScriptNavigation.Resolve(select, 0, 6, tracks, configs));
    }

    private static ScriptResource Resource(string name, double start, params double[] bookmarks)
        => new(name, "test", new KeyframeCollection([new(0, .2), new(start, .2), new(start + 1, .8)]),
            new ChapterCollection(), new(bookmarks.Select((position, index) => new Bookmark($"mark-{index}", position))));
}
