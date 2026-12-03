using MultiFunPlayer.Common;

namespace MultiFunPlayer.Application;

/// <summary>Owns the monotonic and media clocks for one routed playback session.</summary>
public sealed class RoutePlaybackSession
{
    private PlaybackSession _playback = new();
    private ClockSample? _previous;
    private long _segmentRevision;

    public PlaybackSyncOptions Sync
    {
        get => _playback.Sync;
        set => _playback.Sync = value;
    }

    // Registry supplies an immutable, canonical list. Null is the ordinary route.
    public IReadOnlyList<string>? DetachedScriptAxes { get; set; }
    public string? MediaResourceIdentity { get; set; }

    /// <summary>Opt into generating original-style events for a polled output.</summary>
    public bool CapturePolledAxisEvents { get; set; }

    public bool NeedsTicks => _playback.NeedsTicks;

    public void Reset()
    {
        _playback = new PlaybackSession { Sync = Sync };
        _previous = null;
    }

    // Discard prior-segment smoothing history, not history between wraps of the same segment.
    public void SetSegmentRevision(long revision)
    {
        if (revision == _segmentRevision) return;
        _segmentRevision = revision;
        Reset();
    }

    public OutputFrame Step(string scriptId, TimeSpan position, TimeSpan monotonicTime, bool playing,
        double playbackSpeed, IReadOnlyDictionary<string, KeyframeCollection> tracks,
        IReadOnlyDictionary<string, AxisConfiguration> configurations, long seekRevision = 0)
        => Step(scriptId, position, monotonicTime, playing, playbackSpeed, tracks, configurations, out _, seekRevision);

    /// <summary>Also returns the same tick's unmapped axis diagnostics for acceptance replay.</summary>
    public OutputFrame Step(string scriptId, TimeSpan position, TimeSpan monotonicTime, bool playing,
        double playbackSpeed, IReadOnlyDictionary<string, KeyframeCollection> tracks,
        IReadOnlyDictionary<string, AxisConfiguration> configurations,
        out IReadOnlyDictionary<string, PlaybackSample> samples, long seekRevision = 0)
    {
        var seconds = position.TotalSeconds;
        var delta = 0d;
        var startsNewTimeline = _previous is null;
        var discardDetachedHistory = false;
        var detached = DetachedScriptAxes is { Count: > 0 } ? DetachedScriptAxes : null;
        if (_previous is { } previous)
        {
            var elapsed = Math.Max(0, (monotonicTime - previous.MonotonicTime).TotalSeconds);
            delta = Math.Min(elapsed, 0.25);
            if (!string.Equals(previous.ScriptId, scriptId, StringComparison.OrdinalIgnoreCase))
            {
                _playback.NotifyScriptChanged();
                discardDetachedHistory = true;
                startsNewTimeline = true;
            }
            if (!string.Equals(previous.MediaIdentity, MediaResourceIdentity, StringComparison.Ordinal))
            {
                discardDetachedHistory |= previous.DetachedAxes is not null || detached is not null;
                startsNewTimeline |= discardDetachedHistory || CapturePolledAxisEvents;
            }
            if (!ReferenceEquals(previous.DetachedAxes, detached)
                && (previous.DetachedAxes is null || detached is null
                    || !previous.DetachedAxes.SequenceEqual(detached, StringComparer.OrdinalIgnoreCase)))
                startsNewTimeline = true;
            if (previous.Playing != playing)
            {
                _playback.NotifyPlayPause();
                startsNewTimeline = true;
            }
            // Normal playback during a host stall is not a seek. Only the
            // integration step is capped; prediction uses true elapsed time.
            var expected = previous.Position + (previous.Playing ? elapsed * previous.Speed : 0);
            if (previous.SeekRevision != seekRevision || Math.Abs(seconds - expected) > 0.35)
            {
                _playback.NotifySeek();
                startsNewTimeline = true;
            }
        }
        var speed = double.IsFinite(playbackSpeed) ? Math.Clamp(playbackSpeed, 0.25, 4) : 1;
        _previous = new(scriptId, monotonicTime, seconds, playing, speed, seekRevision, detached, MediaResourceIdentity);
        var polled = CapturePolledAxisEvents ? new List<PolledAxisEvent>() : null;
        samples = _playback.Step(seconds, delta, playing, tracks, configurations, detached, discardDetachedHistory, polled);
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (axis, sample) in samples)
        {
            if (sample.Value is not { } value)
                continue;
            values[axis] = configurations.TryGetValue(axis, out var configuration)
                ? configuration.Apply(value) : value;
        }
        return new OutputFrame(position, values, delta > 0 ? delta * 1000 : null)
        {
            StartsNewTimeline = startsNewTimeline,
            PolledAxisEvents = polled?.ToArray()
        };
    }

    private readonly record struct ClockSample(string ScriptId, TimeSpan MonotonicTime,
        double Position, bool Playing, double Speed, long SeekRevision, IReadOnlyList<string>? DetachedAxes, string? MediaIdentity);
}
