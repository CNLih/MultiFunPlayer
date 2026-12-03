using MultiFunPlayer.Application;

namespace MultiFunPlayer.Infrastructure.Output;

/// <summary>
/// Samples engine frames for a target without moving timing responsibility into
/// the engine. The wrapped sink still owns transport backpressure and errors.
/// </summary>
public sealed class RateLimitedOutputSink : IOutputSink, IOutputSinkDiagnostics,
    IOutputSinkErrorDiagnostics, IOutputSinkFaults, IOutputSinkQueueDiagnostics, IOutputTimelineControl, IDisposable, IAsyncDisposable
{
    // PeriodicTimer and NAS/container scheduling can arrive early. Keep the
    // configured rate as the target while avoiding drops caused only by up to
    // 10% scheduler jitter at the exact boundary.
    private const double SamplingToleranceRatio = 0.10;
    private readonly IOutputSink _inner;
    private readonly IOutputSinkFaults? _innerFaults;
    private readonly bool _samplingEnabled;
    private readonly TimeSpan _minimumInterval;
    private readonly TimeSpan _samplingTolerance;
    private readonly bool _integerDecimation;
    private readonly TimeSpan _idleResetInterval;
    private readonly TimeProvider _clock;
    private readonly object _samplingGate = new();
    private long? _lastAcceptedTimestamp;
    private long _cadenceEpoch;
    private TimeSpan _nextDeadline;
    private long _sentFrames;
    private long _droppedFrames;
    private long _failedFrames;
    private long _lastSentAtUtcTicks;
    private string? _lastError;
    private int _disposed;

    public RateLimitedOutputSink(IOutputSink inner, int updateRateHz, int? sourceRateHz = null,
        TimeProvider? timeProvider = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (updateRateHz is < PlaybackRates.MinimumHz or > PlaybackRates.MaximumHz)
            throw new ArgumentOutOfRangeException(nameof(updateRateHz),
                $"Output rate must be between {PlaybackRates.MinimumHz} and {PlaybackRates.MaximumHz} Hz.");
        if (sourceRateHz is <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceRateHz), "Source rate must be positive.");
        _innerFaults = inner as IOutputSinkFaults;
        if (_innerFaults is not null)
            _innerFaults.Faulted += HandleInnerFault;
        UpdateRateHz = updateRateHz;
        _samplingEnabled = sourceRateHz is null || updateRateHz < sourceRateHz;
        _minimumInterval = TimeSpan.FromSeconds(1d / updateRateHz);
        // An integer decimator should continue to select the same upstream
        // slot instead of flipping between adjacent ticks when the actual
        // source phase straddles a narrow early-admission boundary. Allow
        // half a source slot only when there is an exact integer ratio.
        var toleranceTicks = (long)(_minimumInterval.Ticks * SamplingToleranceRatio);
        if (sourceRateHz is { } upstream)
        {
            _integerDecimation = upstream > updateRateHz && upstream % updateRateHz == 0;
            var halfSlotTicks = TimeSpan.TicksPerSecond / (2L * upstream);
            toleranceTicks = _integerDecimation ? halfSlotTicks : Math.Min(toleranceTicks, halfSlotTicks);
        }
        _samplingTolerance = TimeSpan.FromTicks(Math.Max(1, toleranceTicks));
        _idleResetInterval = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond * 250, _minimumInterval.Ticks * 3));
        _clock = timeProvider ?? TimeProvider.System;
    }

    public int UpdateRateHz { get; }

    public long SentFrames => Interlocked.Read(ref _sentFrames);
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public long SupersededFrames => (_inner as IOutputSinkQueueDiagnostics)?.SupersededFrames ?? 0;
    public long FailedFrames => Interlocked.Read(ref _failedFrames);
    public DateTimeOffset? LastSentAtUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastSentAtUtcTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }
    public string? LastError => Volatile.Read(ref _lastError)
        ?? (_inner as IOutputSinkErrorDiagnostics)?.LastError;

    public event Action<Exception>? Faulted;

    public void Publish(OutputFrame frame) => PublishCore(frame, isExplicitPose: false);

    /// <summary>Always forward a deliberate override and preserve its requested time field.</summary>
    public void PublishPose(OutputFrame frame) => PublishCore(frame, isExplicitPose: true);

    private void PublishCore(OutputFrame frame, bool isExplicitPose)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(frame);
        if (isExplicitPose)
            frame = frame with { StartsNewTimeline = true };
        if (!_samplingEnabled)
        {
            // Matching-rate targets are already scheduled by the producer.
            // Keep their original elapsed time and their existing formatting.
            Forward(frame.IntervalMilliseconds.HasValue
                ? frame : frame with { IntervalMilliseconds = _minimumInterval.TotalMilliseconds });
            return;
        }

        lock (_samplingGate)
        {
            var now = _clock.GetTimestamp();
            var elapsed = _lastAcceptedTimestamp is { } last ? _clock.GetElapsedTime(last, now) : TimeSpan.Zero;
            var rebase = _lastAcceptedTimestamp is null || frame.StartsNewTimeline || elapsed > _idleResetInterval;
            var phase = rebase ? TimeSpan.Zero : _clock.GetElapsedTime(_cadenceEpoch, now);
            if (!rebase && (phase < _nextDeadline - _samplingTolerance
                || (_integerDecimation && elapsed < _minimumInterval - _samplingTolerance)))
            {
                Interlocked.Increment(ref _droppedFrames);
                return;
            }

            // The command describes the elapsed target cadence, not the
            // latest source step or the advance of the media playhead.
            var interval = rebase || elapsed <= TimeSpan.Zero ? _minimumInterval : elapsed;
            Forward(isExplicitPose && frame.IntervalMilliseconds.HasValue
                ? frame : frame with { IntervalMilliseconds = interval.TotalMilliseconds });
            _lastAcceptedTimestamp = now;
            if (rebase)
            {
                _cadenceEpoch = now;
                _nextDeadline = _minimumInterval;
            }
            else
            {
                // Advance the fixed phase, skipping any missed deadlines.
                // Do not catch up by sending several commands at once.
                // If the frame already qualifies for a newer deadline,
                // consume that slot too; a missed deadline cannot turn into
                // a second immediate send when the next source frame arrives.
                var admittedPhase = _integerDecimation ? phase + _samplingTolerance : phase;
                var lateTicks = Math.Max(0, (admittedPhase - _nextDeadline).Ticks);
                var steps = lateTicks / _minimumInterval.Ticks + 1;
                _nextDeadline += TimeSpan.FromTicks(steps * _minimumInterval.Ticks);
            }
        }
    }

    private void Forward(OutputFrame frame)
    {
        try
        {
            _inner.Publish(frame);
            Interlocked.Increment(ref _sentFrames);
            Interlocked.Exchange(ref _lastSentAtUtcTicks, _clock.GetUtcNow().UtcTicks);
            Volatile.Write(ref _lastError, null);
        }
        catch (Exception exception)
        {
            RecordFailure(exception);
            throw;
        }
    }

    public void InvalidateTimeline()
    {
        lock (_samplingGate)
        {
            // A fresh paused sample can return at the exact same media position.
            _lastAcceptedTimestamp = null;
            if (_inner is IOutputTimelineControl timeline)
                timeline.InvalidateTimeline();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_innerFaults is not null)
            _innerFaults.Faulted -= HandleInnerFault;
        if (_inner is IDisposable disposable)
            disposable.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_innerFaults is not null)
            _innerFaults.Faulted -= HandleInnerFault;
        switch (_inner)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    private void HandleInnerFault(Exception exception) => RecordFailure(exception);

    private void RecordFailure(Exception exception)
    {
        Interlocked.Increment(ref _failedFrames);
        Volatile.Write(ref _lastError, exception.Message);
        try
        {
            Faulted?.Invoke(exception);
        }
        catch
        {
            // Diagnostics subscribers must not terminate an output worker.
        }
    }
}
