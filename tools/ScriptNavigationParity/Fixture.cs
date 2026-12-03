extern alias frozenCore;
#if SEGMENT_CANDIDATE
extern alias portableApplication;
using Candidate = portableApplication::MultiFunPlayer.Application;
#endif
using System.Text.Json;
using MultiFunPlayer.Common;
using MultiFunPlayer.Script;
using CoreAxis = frozenCore::MultiFunPlayer.Common.DeviceAxis;
using CoreReader = frozenCore::MultiFunPlayer.Script.FunscriptReader;

CoreAxis.InitializeDefaults();
var raw = File.ReadAllText(args[0]);
var old = FunscriptReader.Default.FromText("parity.funscript", "fixture", raw);
var linux = CoreReader.Default.FromText("parity.funscript", "fixture", raw);
if (!old.IsMultiAxis || !linux.IsMultiAxis) throw new InvalidDataException("Expected both reader paths to parse two axes");
var legacyTracks = old.Resources.Select(x => new
{
    axis = x.Key.Name,
    keys = x.Value.Keyframes.Select(y => new { position = y.Position, value = y.Value }),
    chapters = x.Value.Chapters.Select(y => new { name = y.Name, start = y.StartPosition, end = y.EndPosition }),
    bookmarks = x.Value.Bookmarks.Select(y => new { name = y.Name, position = y.Position }),
}).OrderBy(x => x.axis).ToArray();
var frozenTracks = linux.Resources.Select(x => new
{
    axis = x.Key.Name,
    keys = x.Value.Keyframes.Select(y => new { position = y.Position, value = y.Value }),
    chapters = x.Value.Chapters.Select(y => new { name = y.Name, start = y.StartPosition, end = y.EndPosition }),
    bookmarks = x.Value.Bookmarks.Select(y => new { name = y.Name, position = y.Position }),
}).OrderBy(x => x.axis).ToArray();
Emit(new { kind = "metadata", legacy = legacyTracks, linux = frozenTracks });
var input = new LegacyNavigation(old.Resources, 6.5);
foreach (var type in new[] { "Bookmark", "Chapter" })
{
    foreach (var name in new[] { "oPENING", "later", "书签", "Intro", "连接段", "ENDING", "missing" })
        Nav(type, "SeekToByName", 0, name);
    foreach (var index in new[] { -1, 0, 1, 2, 3 })
        Nav(type, "SeekToByIndex", 0, index);
    foreach (var position in new[] { 0, .3, 1.25, 2.75, 5.9 })
    {
        Nav(type, "SeekToNext", position, null);
        Nav(type, "SeekToPrev", position, null);
    }
}
foreach (var offset in new[] { -5d, 0d, .25, 7d })
foreach (var position in new[] { 0d, 2d })
foreach (var gated in new[] { true, false })
{
    input.MediaPosition = position;
    input.Seeks.Clear();
    input.ScriptStart(offset, gated);
    Emit(new { kind = "script-start", offset, position, gated, seeks = input.Seeks });
}
foreach (var position in new[] { 0, .8, 1.9, 2.05, 3.8, 6.4, 7.1 })
{
    input.ClearMediaLoop();
    input.MediaPosition = position;
    input.Seeks.Clear();
    input.SetMediaLoopFromCurrentChapter();
    Emit(new { kind = "chapter-loop", position, start = input.MediaLoopSegment.StartPosition,
        end = input.MediaLoopSegment.EndPosition, seeks = input.Seeks });
}
foreach (var config in new[] { (start: 1.1, end: 1.8), (start: 3.7, end: 3.9), (start: 2.0, end: 1.0) })
{
    input.Seeks.Clear();
    input.SetMediaLoop(config.start, config.end);
    Emit(new { kind = "loop-config", config.start, config.end, valid = input.MediaLoopSegment.IsValid,
        effectiveStart = input.MediaLoopSegment.StartPosition, effectiveEnd = input.MediaLoopSegment.EndPosition,
        seeks = input.Seeks });
    if (!input.MediaLoopSegment.IsValid) continue;
    input.MediaPosition = input.Seeks.Single();
    input.Seeks.Clear();
    var preceding = 0;
    for (var tick = 1; input.Loops < 100 && tick <= 10000; tick++)
    {
        input.MediaPosition += .01;
        input.Tick(.01);
        if (input.Seeks.Count == 0) continue;
        var seek = input.Seeks.Single();
        Emit(new { kind = "loop-cycle", config.start, config.end, cycle = ++input.Loops, tick,
            measuredElapsed = (tick - preceding) / 100d, trigger = input.MediaPosition, seek });
        preceding = tick;
        input.MediaPosition = seek; // Immediate acknowledgement at the synthetic clock boundary.
        input.Seeks.Clear();
    }
    if (input.Loops != 100) throw new InvalidDataException("Missing repeated desktop reference segment transitions");
    input.Loops = 0;
}

var edits = new (string Field, double? Value)[] { ("start", 2), ("end", 4), ("start", 4), ("end", 2),
    ("start", -.25), ("end", null), ("end", 3), ("start", null), ("start", 2.5) };
var explicitSeeks = new[] { .999, 1, 1.001, 2, 3.999, 4, 4.001 };
input.ClearMediaLoop();
foreach (var (field, value) in edits)
{
    input.Seeks.Clear();
    // The desktop setters receive a nonfinite number when an individual boundary
    // is removed; the raw pinned segment property normalizes it to null.
    if (field == "start") input.SetMediaLoopStart(value ?? double.NaN);
    else input.SetMediaLoopEnd(value ?? double.NaN);
    Emit(new { kind = "loop-edit", field, value, start = input.MediaLoopSegment.StartPosition,
        end = input.MediaLoopSegment.EndPosition, seeks = input.Seeks });
}
foreach (var position in explicitSeeks)
{
    input.SetMediaLoop(2, 3);
    input.ObserveExplicitSeek(position);
    Emit(new { kind = "loop-seek", position, active = input.MediaLoopSegment.IsValid });
}

#if SEGMENT_CANDIDATE
using (var candidateTrace = new StreamWriter(args[1]))
{
    const double duration = 6.5;
    var loop = new Candidate.PlaybackSegmentLoop();
    var tracks = linux.Resources.Select(x => new Candidate.AxisScript(x.Key.Name, x.Value)).ToArray();
    var configs = new Dictionary<string, Candidate.AxisConfiguration>();
    foreach (var position in new[] { 0, .8, 1.9, 2.05, 3.8, 6.4, 7.1 })
    {
        loop.Clear();
        var chapter = Candidate.ScriptNavigation.FindCurrentChapter(position, tracks, configs);
        var seek = chapter is null ? null : loop.Set(chapter.StartPosition, chapter.EndPosition, duration);
        CandidateRow(new { kind = "chapter-loop", position, start = loop.StartSeconds,
            end = loop.EndSeconds, seeks = Seconds(seek) });
    }
    foreach (var config in new[] { (start: 1.1, end: 1.8), (start: 3.7, end: 3.9), (start: 2.0, end: 1.0) })
    {
        var seekOnSet = loop.Set(config.start, config.end, duration);
        CandidateRow(new { kind = "loop-config", config.start, config.end, valid = loop.IsActive,
            effectiveStart = loop.StartSeconds, effectiveEnd = loop.EndSeconds, seeks = Seconds(seekOnSet) });
        if (!loop.IsActive) continue;
        var position = seekOnSet!.Value.TotalSeconds;
        int cycle = 0, preceding = 0;
        for (var tick = 1; cycle < 100 && tick <= 10000; tick++)
        {
            position += .01;
            if (loop.Advance(.01, position, duration) is not { } wrapped) continue;
            var seek = wrapped.TotalSeconds;
            CandidateRow(new { kind = "loop-cycle", config.start, config.end, cycle = ++cycle, tick,
                measuredElapsed = (tick - preceding) / 100d, trigger = position, seek });
            preceding = tick;
            position = seek;
        }
        if (cycle != 100) throw new InvalidDataException("Missing repeated portable segment transitions");
    }

    loop.Clear();
    foreach (var (field, value) in edits)
    {
        var seek = field == "start" ? loop.SetStart(value ?? double.NaN, duration) : loop.SetEnd(value ?? double.NaN, duration);
        CandidateRow(new { kind = "loop-edit", field, value, start = loop.StartSeconds, end = loop.EndSeconds, seeks = Seconds(seek) });
    }
    foreach (var position in explicitSeeks)
    {
        loop.Set(2, 3, duration);
        loop.OnExplicitSeek(position);
        CandidateRow(new { kind = "loop-seek", position, active = loop.IsActive });
    }

    void CandidateRow(object value) => candidateTrace.WriteLine(JsonSerializer.Serialize(value));
    static double[] Seconds(TimeSpan? seek) => seek.HasValue ? [seek.Value.TotalSeconds] : [];
}
#endif

void Nav(string type, string action, double position, object? selector)
{
    input.MediaPosition = position;
    input.Seeks.Clear();
    input.Navigate(type, action, selector);
    Emit(new { kind = "navigation", type, action, position, selector, seeks = input.Seeks });
}
static void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
