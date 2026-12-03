using System.Diagnostics;
using MultiFunPlayer.Application;
using MultiFunPlayer.Infrastructure.Media;

namespace MultiFunPlayer.Server;

internal enum ExternalSegmentPhase { Dispatching, AwaitingObservation, Running, Faulted, Retired, Released }

internal readonly record struct ExternalSegmentDecision(bool Publish, TimeSpan? Seek = null, bool Release = false);

/// <summary>Controls admission to an external route after an independently observed seek.</summary>
internal sealed class ExternalSegmentPlayback
{
    private static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromSeconds(3);
    private readonly PlaybackSegmentLoop _loop = new();
    private readonly NetworkMediaState _media;
    private readonly long _connection;
    private long _lastTimestamp;
    private long _revision;
    private long _accepted;
    private TimeSpan? _explicitDestination;

    internal ExternalSegmentPlayback(double start, double end, MediaClockSample sample)
    {
        _media = sample.Observation!.State;
        _connection = sample.ConnectionEpoch;
        Start = _loop.Set(start, end, _media.Duration.TotalSeconds)!.Value;
        End = TimeSpan.FromSeconds(end);
        _revision = sample.SeekRevision;
    }

    internal TimeSpan Start { get; }
    internal TimeSpan End { get; }
    internal ExternalSegmentPhase Phase { get; private set; } = ExternalSegmentPhase.Dispatching;

    internal void CompleteDispatch(ObservedSeekDispatch? dispatch)
    {
        if (Phase != ExternalSegmentPhase.Dispatching) return;
        if (dispatch is null)
        {
            Phase = ExternalSegmentPhase.Faulted;
            return;
        }
        _accepted = dispatch.AcceptedTimestamp;
        _explicitDestination = null;
        _revision = dispatch.SeekRevision;
        Phase = ExternalSegmentPhase.AwaitingObservation;
    }

    /// <summary>Return whether output may proceed, and a new seek intent at most once per wrap.</summary>
    internal ExternalSegmentDecision Step(MediaClockSample? sample, TimeSpan predicted, long timestamp)
    {
        var elapsed = _lastTimestamp == 0 ? 0 : Stopwatch.GetElapsedTime(_lastTimestamp, timestamp).TotalSeconds;
        _lastTimestamp = timestamp;
        if (Phase is ExternalSegmentPhase.Retired or ExternalSegmentPhase.Released) return default;
        if (sample is { HasActiveMedia: true, Observation.State: var state }
            && (sample.ConnectionEpoch != _connection || !NetworkMediaSourceAdapter.SameMedia(_media, state)))
            Phase = ExternalSegmentPhase.Retired;
        if (Phase is ExternalSegmentPhase.Dispatching or ExternalSegmentPhase.Faulted or ExternalSegmentPhase.Retired)
            return default;
        if (sample is { Connected: true, HasActiveMedia: true } && sample.SeekRevision > _revision)
        {
            // Only a known explicit command on this revision can supersede an
            // earlier automatic seek. Other timeline changes stay fail-closed.
            if (sample.LastExplicitSeek is not { } manual || manual.Revision != sample.SeekRevision)
            {
                Phase = ExternalSegmentPhase.Faulted;
                return default;
            }
            _revision = manual.Revision;
            _accepted = manual.AcceptedTimestamp;
            _explicitDestination = manual.Target;
            Phase = ExternalSegmentPhase.AwaitingObservation;
        }
        if (Phase == ExternalSegmentPhase.AwaitingObservation
            && Stopwatch.GetElapsedTime(_accepted, timestamp) >= ConfirmationTimeout)
        {
            Phase = ExternalSegmentPhase.Faulted;
            return default;
        }
        if (sample is not { Connected: true, HasActiveMedia: true, Observation: { } observation }
            || sample.IsStaleAt(timestamp) || sample.SeekRevision < _revision)
            return default;

        if (Phase == ExternalSegmentPhase.AwaitingObservation)
        {
            // Use the independent poll, not the optimistic status position or
            // a poll that started before this HTTP command was accepted.
            if (observation.StartedTimestamp <= _accepted) return default;
            var elapsedSinceCommand = Stopwatch.GetElapsedTime(_accepted, sample.LastSuccessfulPollTimestamp).TotalSeconds;
            var progressLimit = .12 + Math.Max(0, elapsedSinceCommand) * (observation.State.Playing
                ? Math.Clamp(observation.State.PlaybackSpeed, .25, 4) : 0);
            var observed = observation.State.Position;
            if (_explicitDestination is { } target)
            {
                var offset = (observed - target).TotalSeconds;
                if (offset < -.12 || offset > progressLimit) return default;
                // Positional corroboration alone may accept an unchanged sample
                // just inside the margin. An unbounded release needs independent
                // evidence that the remote actually crossed the clearing margin.
                if (_loop.IsOutsideSeekTolerance(target.TotalSeconds) && !_loop.IsOutsideSeekTolerance(observed.TotalSeconds))
                    return default;
                _loop.OnExplicitSeek(target.TotalSeconds);
                _explicitDestination = null;
                if (!_loop.IsActive)
                {
                    Phase = ExternalSegmentPhase.Released;
                    return new(false, Release: true);
                }
            }
            else if (!Within(observed) || (observed - Start).TotalSeconds > progressLimit) return default;
            Phase = ExternalSegmentPhase.Running;
            elapsed = 0; // acknowledgement time is not part of this lap
        }
        if (sample.State.Playing && observation.State.Playing && _loop.Advance(elapsed, predicted.TotalSeconds, _media.Duration.TotalSeconds) is { } seek)
        {
            Phase = ExternalSegmentPhase.Dispatching;
            return new(false, seek);
        }
        return new(Within(predicted));
    }

    internal bool IsCurrentMedia(long epoch, NetworkMediaState state)
        => epoch == _connection && NetworkMediaSourceAdapter.SameMedia(_media, state);

    private bool Within(TimeSpan position) => position >= Start && position < End;
}

/// <summary>One binding owns a single asynchronous seek and is gated until the result is observed.</summary>
internal sealed class ExternalSegmentBinding(RuntimeSourceRouteDefinition owner, MediaSourceRegistry sources,
    double start, double end, MediaClockSample sample, long generation)
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ExternalSegmentPlayback _playback = new(start, end, sample);
    private Task<ObservedSeekDispatch?>? _dispatch;
    private bool _disposed;

    internal RuntimeSourceRouteDefinition Owner { get; } = owner;
    internal long Generation { get; } = generation;
    internal double StartSeconds => _playback.Start.TotalSeconds;
    internal double EndSeconds => _playback.End.TotalSeconds;
    internal ExternalSegmentPhase Phase { get { lock (_gate) return _playback.Phase; } }
    internal bool IsCurrentSample(MediaClockSample sample, long seekRevision)
        => sample is { Connected: true, HasActiveMedia: true, Observation.State: var current }
            && sample.SeekRevision == seekRevision && _playback.IsCurrentMedia(sample.ConnectionEpoch, current);
    internal bool HasDispatch { get { lock (_gate) return _dispatch is { IsCompleted: false }; } }

    internal void Start(MediaClockSample clock)
    {
        lock (_gate)
            if (!_disposed) _dispatch = sources.SendObservedSeekAsync(Owner.SourceId, _playback.Start,
                clock, requirePlaying: false, _lifetime.Token);
    }

    internal (bool Publish, bool Awaiting, bool Release) Step(MediaClockSample? clock, TimeSpan position, long timestamp)
    {
        lock (_gate)
        {
            if (_disposed) return default;
            if (_dispatch is { IsCompleted: true })
            {
                _playback.CompleteDispatch(_dispatch.IsCompletedSuccessfully ? _dispatch.Result : null);
                _dispatch = null;
            }
            var decision = _playback.Step(clock, position, timestamp);
            if (decision.Seek is { } target && clock is not null)
                _dispatch = sources.SendObservedSeekAsync(Owner.SourceId, target, clock, requirePlaying: true, _lifetime.Token);
            return (decision.Publish, _playback.Phase is ExternalSegmentPhase.Dispatching or ExternalSegmentPhase.AwaitingObservation,
                decision.Release);
        }
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            if (_dispatch is { IsCompleted: false } active)
                _ = active.ContinueWith(_ => _lifetime.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            else _lifetime.Dispose();
        }
    }
}
