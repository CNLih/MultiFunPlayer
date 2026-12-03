using MultiFunPlayer.Common;
using MultiFunPlayer.Script;

internal sealed partial class LegacyNavigation
{
    private readonly Dictionary<DeviceAxis, BookmarkCollection> AxisBookmarks;
    private readonly Dictionary<DeviceAxis, ChapterCollection> AxisChapters;
    private readonly Dictionary<DeviceAxis, KeyframeCollection> AxisKeyframes;
    private readonly ShortcutCapture _actions = new();
    private NLog.Logger Logger { get; } = new();
    private EventSink _eventAggregator { get; }
    private sealed record MediaSeekMessage(TimeSpan Position);
    private sealed class EventSink(List<double> positions)
    {
        public void Publish(MediaSeekMessage message) => positions.Add(message.Position.TotalSeconds);
    }
    internal LegacyNavigation(Dictionary<DeviceAxis, IScriptResource> resources, double duration)
    {
        AxisBookmarks = resources.ToDictionary(x => x.Key, x => x.Value.Bookmarks);
        AxisChapters = resources.ToDictionary(x => x.Key, x => x.Value.Chapters);
        AxisKeyframes = resources.ToDictionary(x => x.Key, x => x.Value.Keyframes);
        MediaDuration = duration;
        _eventAggregator = new(Seeks);
        LoadActions(_actions);
    }
    internal List<double> Seeks { get; } = [];
    public int Loops { get; set; }
    public double MediaPosition { get; set; }
    public double MediaDuration { get; }
    public MediaLoopSegment MediaLoopSegment { get; } = new();
    private double mediaLoopUpdateTime;
    private double deltaTime;
    internal void Tick(double elapsed) { deltaTime = elapsed; UpdateMediaLoop(); }
    internal void Navigate(string type, string action, object? selector) => _actions.Invoke($"Media::{type}::{action}", selector);
    internal void ScriptStart(double offset, bool onlyWhenBefore) => SeekMediaToScriptStart(offset, onlyWhenBefore);

    private sealed class ShortcutCapture
    {
        private readonly Dictionary<string, Action<object?>> _invoke = new();
        internal void RegisterAction(string name, Action action) => _invoke.Add(name, _ => action());
        internal void RegisterAction<T>(string name, Func<Descriptor, Descriptor> _, Action<T> action) =>
            _invoke.Add(name, value => action((T)value!));
        internal void Invoke(string name, object? value) => _invoke[name](value);
        internal sealed class Descriptor
        {
            internal Descriptor WithLabel(string _) => this;
            internal Descriptor AsNumericUpDown(int minimum) => this;
        }
    }
}

// The reader calls only TryParse for these synthetic standard axis IDs. The
// portable side uses the real frozen DeviceAxis table, not this tiny shim.
namespace MultiFunPlayer.Common
{
    public sealed record DeviceAxis(string Name)
    {
        public static bool TryParse(string name, out DeviceAxis axis)
        {
            axis = new(name.ToUpperInvariant());
            return axis.Name is "L0" or "R0";
        }
    }

    internal static class NavigationFixtureExtensions
    {
        internal static IEnumerable<T> NotNull<T>(this IEnumerable<T> items) where T : class => items.Where(x => x != null);
        internal static bool TryGet<T>(this IReadOnlyList<T> list, int index, out T value)
        {
            value = index >= 0 && index < list.Count ? list[index] : default!;
            return index >= 0 && index < list.Count;
        }
    }
}

namespace NLog
{
    internal sealed class Logger
    {
        public void Trace(string _, params object[] args) { }
        public void Info(string _, params object[] args) { }
        public void Error(Exception _, string __, params object[] args) { }
    }
    internal static class LogManager
    {
        public static Logger GetCurrentClassLogger() => new();
    }
}
internal class PropertyChangedBase { }
