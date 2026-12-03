using MultiFunPlayer.Common;
using MultiFunPlayer.Script;

namespace MultiFunPlayer.Application;

public enum ScriptNavigationAction
{
    BookmarkName, BookmarkIndex, BookmarkNext, BookmarkPrevious,
    ChapterName, ChapterIndex, ChapterNext, ChapterPrevious,
    ScriptStart
}

public sealed record ScriptNavigationSelection(ScriptNavigationAction Action, string? Name = null,
    int? Index = null, double OffsetSeconds = 0, bool OnlyWhenBefore = false);

/// <summary>Desktop navigation on the effective routed script resources, independent of UI and clock transport.</summary>
public static class ScriptNavigation
{
    public static double? Resolve(ScriptNavigationSelection selection, double positionSeconds, double durationSeconds,
        IReadOnlyCollection<AxisScript> tracks, IReadOnlyDictionary<string, AxisConfiguration> configurations,
        IReadOnlyList<string>? detachedAxes = null)
    {
        if (!double.IsFinite(positionSeconds) || !double.IsFinite(durationSeconds) || durationSeconds <= 0
            || !double.IsFinite(selection.OffsetSeconds))
            return null;
        var resources = EffectiveResources(tracks, configurations, detachedAxes).ToArray();
        var destination = selection.Action switch
        {
            ScriptNavigationAction.ScriptStart => ScriptStart(resources.Select(x => x.Keyframes)
                .FirstOrDefault(keys => keys is not null), positionSeconds, durationSeconds, selection),
            ScriptNavigationAction.BookmarkName or ScriptNavigationAction.BookmarkIndex
                or ScriptNavigationAction.BookmarkNext or ScriptNavigationAction.BookmarkPrevious
                => Bookmark(resources.Select(x => x.Bookmarks).FirstOrDefault(x => x is not null), positionSeconds, selection),
            ScriptNavigationAction.ChapterName or ScriptNavigationAction.ChapterIndex
                or ScriptNavigationAction.ChapterNext or ScriptNavigationAction.ChapterPrevious
                => Chapter(resources.Select(x => x.Chapters).FirstOrDefault(x => x is not null), positionSeconds, selection),
            _ => null
        };
        return destination is { } seconds && double.IsFinite(seconds) ? Math.Clamp(seconds, 0, durationSeconds) : null;
    }

    public static Chapter? FindCurrentChapter(double positionSeconds, IReadOnlyCollection<AxisScript> tracks,
        IReadOnlyDictionary<string, AxisConfiguration> configurations, IReadOnlyList<string>? detachedAxes = null)
    {
        if (!double.IsFinite(positionSeconds)) return null;
        var chapters = EffectiveResources(tracks, configurations, detachedAxes)
            .Select(resource => resource.Chapters).FirstOrDefault(items => items is not null);
        return chapters is not null && chapters.TryFindIntersecting(positionSeconds, 1, out var chapter) ? chapter : null;
    }

    private static IEnumerable<IScriptResource> EffectiveResources(IReadOnlyCollection<AxisScript> tracks,
        IReadOnlyDictionary<string, AxisConfiguration> configurations, IReadOnlyList<string>? detachedAxes)
    {
        var names = tracks.ToDictionary(x => x.AxisName, x => x.Resource, StringComparer.OrdinalIgnoreCase);
        var ordered = DeviceAxis.All.Select(axis => axis.Name).Concat(names.Keys.Order(StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return ordered.Select(axis => Find(axis, new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
            .OfType<IScriptResource>();

        IScriptResource? Find(string axis, HashSet<string> visited)
        {
            if (!visited.Add(axis) || detachedAxes?.Contains(axis, StringComparer.OrdinalIgnoreCase) is true)
                return null;
            names.TryGetValue(axis, out var own);
            var playback = configurations.GetValueOrDefault(axis)?.Playback;
            return playback?.LinkAxis is { Length: > 0 } link
                && (playback.LinkHasPriority || own?.Keyframes is not { Count: > 0 })
                ? Find(link, visited) : own;
        }
    }

    private static double? ScriptStart(KeyframeCollection? keys, double position, double duration,
        ScriptNavigationSelection selection)
    {
        if (keys is null)
            return null;
        var index = keys.SkipGap(0);
        if (index < 0 || index >= keys.Count)
            return null;
        var target = Math.Max(Math.Min(keys[index].Position, duration) + selection.OffsetSeconds, 0);
        return selection.OnlyWhenBefore && target <= position ? null : target;
    }

    private static double? Bookmark(BookmarkCollection? items, double position, ScriptNavigationSelection selection)
    {
        if (items is null)
            return null;
        if (selection.Action == ScriptNavigationAction.BookmarkName)
            return selection.Name is { } name && items.TryFindByName(name, out var item) ? item.Position : null;
        var index = selection.Action switch
        {
            ScriptNavigationAction.BookmarkNext => items.SearchForIndexAfter(position + 1.5),
            ScriptNavigationAction.BookmarkPrevious => items.SearchForIndexBefore(position - 1.5),
            _ => selection.Index ?? -1
        };
        return index >= 0 && index < items.Count ? items[index].Position : null;
    }

    private static double? Chapter(ChapterCollection? items, double position, ScriptNavigationSelection selection)
    {
        if (items is null)
            return null;
        if (selection.Action == ScriptNavigationAction.ChapterName)
            return selection.Name is { } name && items.TryFindByName(name, out var item) ? item.StartPosition : null;
        var index = selection.Action switch
        {
            ScriptNavigationAction.ChapterNext => items.SearchForIndexAfter(position + 1.5),
            ScriptNavigationAction.ChapterPrevious => items.SearchForIndexBefore(position - 1.5),
            _ => selection.Index ?? -1
        };
        return index >= 0 && index < items.Count ? items[index].StartPosition : null;
    }
}
