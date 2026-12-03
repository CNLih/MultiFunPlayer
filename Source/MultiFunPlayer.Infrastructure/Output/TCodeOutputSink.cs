using System.Text;
using System.Threading.Channels;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Transport;

namespace MultiFunPlayer.Infrastructure.Output;

/// <summary>
/// Application output sink backed by a bounded asynchronous transport queue.
/// Formatting stays on the engine thread, while physical writes run on one
/// target-owned worker so a slow target cannot stall other output targets.
/// </summary>
public sealed class TCodeOutputSink : IOutputSink, IOutputSinkErrorDiagnostics,
    IOutputSinkFaults, IOutputSinkQueueDiagnostics, IOutputTimelineControl, IDisposable, IAsyncDisposable
{
    private const int DefaultQueueCapacity = 64;
    private readonly IOutputTransport _transport;
    private readonly TCodeFormattingOptions _formatting;
    private readonly TCodeAxisPolicy? _axes;
    private readonly bool _sendDirtyValuesOnly;
    private readonly Channel<Command> _queue;
    private readonly TimeSpan? _maximumFrameAge;
    private readonly TimeProvider _time;
    private long _timeline;
    private long _supersededFrames;
    private readonly CancellationTokenSource _workerCancellation = new();
    private readonly Task _worker;
    private string? _lastError;
    private Exception? _fault;
    private int _disposed;

    public TCodeOutputSink(IOutputTransport transport, TCodeFormattingOptions? formatting = null,
        int queueCapacity = DefaultQueueCapacity, TCodeAxisPolicy? axes = null,
        TimeSpan? maximumFrameAge = null, TimeProvider? timeProvider = null, bool sendDirtyValuesOnly = false)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _formatting = formatting ?? new TCodeFormattingOptions();
        _formatting.Validate();
        _axes = axes;
        _sendDirtyValuesOnly = sendDirtyValuesOnly;
        if (queueCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        if (maximumFrameAge is { } age && age <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumFrameAge));
        _maximumFrameAge = maximumFrameAge;
        _time = timeProvider ?? TimeProvider.System;
        _queue = Channel.CreateBounded<Command>(new BoundedChannelOptions(queueCapacity)
        {
            FullMode = _maximumFrameAge.HasValue ? BoundedChannelFullMode.DropOldest : BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        }, _ => Interlocked.Increment(ref _supersededFrames));
        _worker = ProcessQueueAsync(_workerCancellation.Token);
    }

    public string TransportId => _transport.Id;

    public long SupersededFrames => Interlocked.Read(ref _supersededFrames);

    public string? LastError => Volatile.Read(ref _lastError);

    public event Action<Exception>? Faulted;

    public void Publish(OutputFrame frame)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(frame);
        var timeline = (_maximumFrameAge.HasValue || _sendDirtyValuesOnly) && frame.StartsNewTimeline
            ? Interlocked.Increment(ref _timeline) : Volatile.Read(ref _timeline);
        var timestamp = _maximumFrameAge.HasValue ? _time.GetTimestamp() : 0;
        var mapped = _axes?.Apply(frame) ?? frame;
        // The fast, default path still formats synchronously. Opt-in dirty
        // filtering compares against successful writes, not queued commands.
        var text = _sendDirtyValuesOnly ? null : TCodeFormatter.Format(mapped, _formatting);
        if (Volatile.Read(ref _fault) is not null)
            throw CreateFault(text ?? string.Empty);
        if (!_transport.IsConnected)
            throw new TCodeOutputException(_transport.Id, text ?? string.Empty,
                new InvalidOperationException("The output transport is not connected."));
        if (!_sendDirtyValuesOnly && string.IsNullOrWhiteSpace(text))
            return;
        var snapshot = _sendDirtyValuesOnly
            ? mapped with { Values = new Dictionary<string, double>(mapped.Values, StringComparer.OrdinalIgnoreCase) }
            : null;
        if (!_queue.Writer.TryWrite(new(text, snapshot, timeline, timestamp)))
            throw new TCodeOutputException(_transport.Id, text ?? string.Empty,
                new OutputTransportQueueFullException(_transport.Id));
    }

    public void InvalidateTimeline()
    {
        if (_maximumFrameAge.HasValue || _sendDirtyValuesOnly)
            Interlocked.Increment(ref _timeline);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _queue.Writer.TryComplete();
        _workerCancellation.Cancel();
        try
        {
            await _worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is the normal shutdown path for a pending write.
        }
        finally
        {
            _workerCancellation.Dispose();
        }
        await _transport.DisposeAsync().ConfigureAwait(false);
    }

    private async Task ProcessQueueAsync(CancellationToken cancellationToken)
    {
        var previousTimeline = long.MinValue;
        var lastSent = _sendDirtyValuesOnly ? new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) : null;
        try
        {
            await foreach (var command in _queue.Reader.ReadAllAsync(cancellationToken)
                .ConfigureAwait(false))
            {
                if (_maximumFrameAge is { } age && (command.Timeline != Volatile.Read(ref _timeline)
                    || _time.GetElapsedTime(command.Timestamp) >= age))
                {
                    Interlocked.Increment(ref _supersededFrames);
                    continue;
                }
                var text = command.Text;
                try
                {
                    Dictionary<string, double>? changes = null;
                    if (command.Frame is { } frame && lastSent is not null)
                    {
                        if (command.Timeline != previousTimeline)
                            lastSent.Clear();
                        previousTimeline = command.Timeline;
                        foreach (var oldAxis in lastSent.Keys.Where(axis => !frame.Values.ContainsKey(axis)).ToArray())
                            lastSent.Remove(oldAxis);
                        changes = new(StringComparer.OrdinalIgnoreCase);
                        foreach (var (axis, raw) in frame.Values)
                        {
                            var value = double.IsFinite(raw) ? Math.Clamp(raw, 0, 1) : 0;
                            if (!lastSent.TryGetValue(axis, out var previous) || IsDirty(axis, value, previous))
                                changes.Add(axis, value);
                        }
                        if (changes.Count == 0)
                            continue;
                        text = TCodeFormatter.Format(frame with { Values = changes }, _formatting);
                    }
                    await _transport.SendAsync(Encoding.UTF8.GetBytes(text!), cancellationToken)
                        .ConfigureAwait(false);
                    if (changes is not null && lastSent is not null)
                        foreach (var (axis, value) in changes)
                            lastSent[axis] = value;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    SetFault(exception is TCodeOutputException
                        ? exception
                        : new TCodeOutputException(_transport.Id, text ?? string.Empty, exception));
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation is the normal shutdown path.
        }
    }

    private void SetFault(Exception exception)
    {
        if (Interlocked.CompareExchange(ref _fault, exception, null) is not null)
            return;
        Volatile.Write(ref _lastError, exception.Message);
        try
        {
            Faulted?.Invoke(exception);
        }
        catch
        {
            // Diagnostics subscribers must not terminate the output worker.
        }
    }

    private bool IsDirty(string axis, double value, double previous)
        => _formatting.OutputPrecision is { } digits
            ? Math.Abs(value - previous) * Math.Pow(10, digits) >= 1
            : DeviceAxis.TryParse(axis, out _)
                ? DeviceAxis.IsValueDirty(value, previous)
                : Math.Abs(value - previous) * 1000 >= 1;

    private readonly record struct Command(string? Text, OutputFrame? Frame, long Timeline, long Timestamp);

    private TCodeOutputException CreateFault(string command)
        => new(_transport.Id, command, Volatile.Read(ref _fault)
            ?? new InvalidOperationException("The output worker has faulted."));
}
