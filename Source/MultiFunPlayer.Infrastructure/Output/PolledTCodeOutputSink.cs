using System.Text;
using System.Threading.Channels;
using MultiFunPlayer.Application;
using MultiFunPlayer.Infrastructure.Transport;

namespace MultiFunPlayer.Infrastructure.Output;

/// <summary>
/// One connection's latest pending event per axis. A blocked connection cannot
/// queue an unbounded sequence of obsolete keyframe destinations. Invalidation
/// covers only events not yet submitted to the transport.
/// </summary>
public sealed class PolledTCodeOutputSink : IOutputSink, IOutputTimelineControl,
    IOutputSinkDiagnostics, IOutputSinkQueueDiagnostics, IOutputSinkErrorDiagnostics,
    IOutputSinkFaults, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropWrite,
    });
    private readonly CancellationTokenSource _stop = new();
    private readonly IOutputTransport _transport;
    private readonly TCodeAxisPolicy? _axes;
    private readonly TCodeFormattingOptions _format;
    private readonly TimeProvider _time;
    private readonly TimeSpan _maximumAge;
    private readonly Task _worker;
    private long _sequence;
    private long _sent;
    private long _superseded;
    private long _failed;
    private long _lastSent;
    private Exception? _fault;
    private int _disposed;

    public PolledTCodeOutputSink(IOutputTransport transport, TCodeAxisPolicy? axes = null,
        int? outputPrecision = null, TimeSpan? maximumAge = null, TimeProvider? timeProvider = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _axes = axes;
        _format = new() { OutputPrecision = outputPrecision, IncludeTrailingNewline = false };
        _format.Validate();
        _maximumAge = maximumAge ?? TimeSpan.FromMilliseconds(250);
        if (_maximumAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumAge));
        _time = timeProvider ?? TimeProvider.System;
        _worker = DrainAsync(_stop.Token);
    }

    public long SentFrames => Interlocked.Read(ref _sent);
    public long DroppedFrames => 0; // Not rate-divided: all intentional removals are superseded events.
    public long FailedFrames => Interlocked.Read(ref _failed);
    public long SupersededFrames => Interlocked.Read(ref _superseded);
    public string? LastError => Volatile.Read(ref _fault)?.Message;
    public DateTimeOffset? LastSentAtUtc => Interlocked.Read(ref _lastSent) is var ticks && ticks > 0
        ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    public event Action<Exception>? Faulted;

    public void Publish(OutputFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (frame.StartsNewTimeline)
                ClearPending();
            if (frame.PolledAxisEvents is not { Count: > 0 } events)
                return;
            if (_fault is not null || !_transport.IsConnected)
                throw new TCodeOutputException(_transport.Id, string.Empty,
                    _fault ?? new InvalidOperationException("The output transport is not connected."));

            foreach (var axisEvent in events)
            {
                if (!TryAxis(axisEvent.Axis, out var name))
                    continue;
                // A new non-command (e.g. loss of the next keyframe) also
                // replaces the prior event for that axis, just like a broadcast slot.
                if (_pending.Remove(name))
                    Interlocked.Increment(ref _superseded);
                if (Encode(name, axisEvent) is { } command)
                    _pending.Add(name, new(command, _time.GetTimestamp(), _sequence++));
            }
            if (_pending.Count != 0)
                _wake.Writer.TryWrite(0);
        }
    }

    public void InvalidateTimeline()
    {
        lock (_gate) ClearPending();
    }

    private void ClearPending()
    {
        Interlocked.Add(ref _superseded, _pending.Count);
        _pending.Clear();
    }

    private static bool TryAxis(string? axis, out string name)
    {
        // TCode has a letter and a digit. This also bounds mailbox cardinality.
        name = string.Empty;
        if (axis is not { Length: 2 } || !char.IsAsciiLetter(axis[0]) || !char.IsAsciiDigit(axis[1]))
            return false;
        name = axis.ToUpperInvariant();
        return true;
    }

    private string? Encode(string name, PolledAxisEvent axisEvent)
    {
        if (axisEvent.TargetValue is not { } value || !double.IsFinite(value)
            || axisEvent.DurationSeconds is not { } seconds || !double.IsFinite(seconds)
            || seconds < 0 || seconds * 1000 >= int.MaxValue - 1)
            return null;
        // A missing duration is not an explicit instantaneous move. The
        // original's NaN conversion isn't established on actual Windows.
        var frame = new OutputFrame(TimeSpan.Zero, new Dictionary<string, double> { [name] = value }, seconds * 1000);
        frame = _axes?.Apply(frame) ?? frame;
        if (frame.Values.Count == 0)
            return null;
        var text = TCodeFormatter.Format(frame, _format);
        return seconds == 0 ? text + "I0\n" : text + "\n";
    }

    private async Task DrainAsync(CancellationToken token)
    {
        string? command = null;
        try
        {
            while (await _wake.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (_wake.Reader.TryRead(out _)) { }
                while (!token.IsCancellationRequested)
                {
                    ValueTask send;
                    lock (_gate)
                    {
                        if (_pending.Count == 0 || token.IsCancellationRequested)
                            break;

                        // Earlier available axes progress independently of a busy axis
                        // receiving new values. Only the newest entry on that axis exists.
                        var (axis, next) = _pending.MinBy(item => item.Value.Sequence);
                        _pending.Remove(axis);
                        if (_time.GetElapsedTime(next.Timestamp) >= _maximumAge)
                        {
                            Interlocked.Increment(ref _superseded);
                            continue;
                        }
                        command = next.Text;
                        // This call is the submission boundary. Invalidation cannot
                        // race between checking the mailbox and handing bytes off.
                        send = _transport.SendAsync(Encoding.UTF8.GetBytes(command), token);
                    }
                    await send.ConfigureAwait(false);
                    Interlocked.Increment(ref _sent);
                    Interlocked.Exchange(ref _lastSent, _time.GetUtcNow().UtcTicks);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (token.IsCancellationRequested)
                return;
            var fault = new TCodeOutputException(_transport.Id, command ?? string.Empty, error);
            lock (_gate)
            {
                Volatile.Write(ref _fault, fault);
                Interlocked.Increment(ref _failed);
                ClearPending();
            }
            try { Faulted?.Invoke(fault); }
            catch { /* Output diagnostics must not terminate another worker. */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _wake.Writer.TryComplete();
        _stop.Cancel();
        InvalidateTimeline();
        await _worker.ConfigureAwait(false);
        _stop.Dispose();
        await _transport.DisposeAsync().ConfigureAwait(false);
    }

    private readonly record struct Pending(string Text, long Timestamp, long Sequence);
}
