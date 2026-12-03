using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.Win32.SafeHandles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using MultiFunPlayer.Application;
using MultiFunPlayer.Infrastructure.Configuration;
using MultiFunPlayer.Infrastructure.Media;
using MultiFunPlayer.Infrastructure.Output;
using MultiFunPlayer.Infrastructure.Serial;
using MultiFunPlayer.Infrastructure.Storage;
using MultiFunPlayer.Infrastructure.Transport;
using MultiFunPlayer.Script;

namespace MultiFunPlayer.Infrastructure.Tests;

public sealed class InfrastructureTests
{
    [Theory]
    [InlineData(3, "L0999I10 L1000I10\n")]
    [InlineData(4, "L09999I10 L10005I10\n")]
    public void TCode_explicit_precision_matches_desktop_rounding(int digits, string expected)
    {
        var frame = new OutputFrame(TimeSpan.Zero,
            new Dictionary<string, double> { ["L0"] = 1, ["L1"] = .0005 }, 10);
        Assert.Equal(expected, TCodeFormatter.Format(frame, new() { OutputPrecision = digits }));
        Assert.DoesNotContain("I10", TCodeFormatter.Format(frame, new()
            { OutputPrecision = digits, OffloadElapsedTime = true }));
    }

    [Fact]
    public async Task RootedStoreRejectsPathTraversal()
    {
        using var temp = new TemporaryDirectory();
        var store = new RootedFileStore(temp.Path);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.ReadTextAsync("../outside.json"));
        Assert.Throws<ArgumentException>(() => store.Resolve(Path.Combine(temp.Path, "outside.json")));
    }

    [Fact]
    public async Task CreateOnlyJsonPreservesExistingConfiguration()
    {
        using var temp = new TemporaryDirectory();
        var store = new RootedFileStore(temp.Path);
        const string path = "output-targets.json";
        var original = new SampleSettings("operator", 42);
        await store.CreateJsonAsync(path, original);
        await Assert.ThrowsAsync<IOException>(() => store.CreateJsonAsync(path, new SampleSettings("imported", 0)));
        Assert.Equal(original, await store.ReadJsonAsync<SampleSettings>(path));
        Assert.Single(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task JsonStoreRoundTripsAndCatalogListsScripts()
    {
        using var temp = new TemporaryDirectory();
        var store = new RootedFileStore(temp.Path);
        var value = new SampleSettings("demo", 42);
        await store.WriteJsonAsync("nested/settings.json", value);

        var loaded = await store.ReadJsonAsync<SampleSettings>("nested/settings.json");
        Assert.Equal(value, loaded);

        await store.WriteTextAsync("demo.funscript", "{\"actions\":[]}");
        await store.WriteTextAsync("ignored.txt", "ignore");
        var catalog = new ScriptCatalog(store);
        var scripts = await catalog.ListAsync();
        Assert.Equal(2, scripts.Count);
        var script = Assert.Single(scripts.Where(x => x.RelativePath == "demo.funscript"));
        Assert.Equal("demo.funscript", script.RelativePath);
        Assert.Equal("{\"actions\":[]}", await catalog.ReadAsync(script.RelativePath));
    }

    [Fact]
    public async Task FileTransportWritesPayload()
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "output.tcode");
        await using var transport = new FileOutputTransport("file-test", path);
        await transport.ConnectAsync();
        await transport.SendAsync(Encoding.UTF8.GetBytes("L0500\n"));
        await transport.DisconnectAsync();

        Assert.Equal("L0500\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task TCodeSinkFormatsValuesAndSurfacesTransportFailure()
    {
        await using var transport = new RecordingTransport("fake");
        await transport.ConnectAsync();
        await using var sink = new TCodeOutputSink(transport);
        sink.Publish(new OutputFrame(TimeSpan.Zero, new Dictionary<string, double> { ["L0"] = 0.5 }));
        for (var attempt = 0; attempt < 40 && transport.Payloads.Count == 0; attempt++)
            await Task.Delay(10);
        Assert.Equal("L0500\n", Assert.Single(transport.Payloads));

        await transport.DisposeAsync();
        var exception = Assert.Throws<TCodeOutputException>(() => sink.Publish(
            new OutputFrame(TimeSpan.Zero, new Dictionary<string, double> { ["L0"] = 0.5 })));
        Assert.Equal("fake", exception.TransportId);
    }

    [Fact]
    public async Task TCodeSinkFormatsInterpolationIntervalWhenProvided()
    {
        await using var transport = new RecordingTransport("fake-interval");
        await transport.ConnectAsync();
        await using var sink = new TCodeOutputSink(transport);
        sink.Publish(new OutputFrame(TimeSpan.Zero, new Dictionary<string, double> { ["L0"] = 0.5 }, 50));
        for (var attempt = 0; attempt < 40 && transport.Payloads.Count == 0; attempt++)
            await Task.Delay(10);
        Assert.Equal("L0500I50\n", Assert.Single(transport.Payloads));
    }

    [Fact]
    public async Task TCode_fixed_dirty_filter_is_per_axis_precision_aware_and_reseeds_on_boundary()
    {
        await using var transport = new GatedFrameTransport();
        transport.Release.SetResult();
        await using var sink = new TCodeOutputSink(transport,
            formatting: new() { OutputPrecision = 4, OffloadElapsedTime = true }, sendDirtyValuesOnly: true);
        OutputFrame Frame(double l0, double r0) => new(TimeSpan.Zero,
            new Dictionary<string, double> { ["L0"] = l0, ["R0"] = r0 }, 10);
        sink.Publish(Frame(.2, .4));
        Assert.Equal("L02000 R04000\n", await transport.ReadFrameAsync());
        sink.Publish(Frame(.20005, .4)); // below one configured unit
        sink.Publish(Frame(.2, .45));
        Assert.Equal("R04500\n", await transport.ReadFrameAsync());
        sink.Publish(Frame(.2, .45) with { StartsNewTimeline = true });
        Assert.Equal("L02000 R04500\n", await transport.ReadFrameAsync());
        sink.Publish(new OutputFrame(TimeSpan.Zero, new Dictionary<string, double> { ["R0"] = .45 }, 10));
        sink.Publish(Frame(.2, .45)); // L0 reappeared after detaching
        Assert.Equal("L02000\n", await transport.ReadFrameAsync());
    }

    [Fact]
    public async Task Polled_mailbox_keeps_the_latest_pending_event_per_axis_without_blocking_another_connection()
    {
        await using var slowTransport = new GatedFrameTransport();
        await using var fastTransport = new GatedFrameTransport();
        fastTransport.Release.SetResult();
        await using var slow = new PolledTCodeOutputSink(slowTransport, outputPrecision: 4);
        await using var fast = new PolledTCodeOutputSink(fastTransport, outputPrecision: 4);
        var first = PolledFrame(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .2, .5));
        slow.Publish(first);
        await slowTransport.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        slow.Publish(PolledFrame(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .3, .15),
            new("R0", PolledAxisEventKind.Script, .35, .1)));
        slow.Publish(PolledFrame(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .8, .25),
            new("R0", PolledAxisEventKind.Script, .5, .35)));
        fast.Publish(PolledFrame(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .6, .3)));
        Assert.Equal("L05999I300\n", await fastTransport.ReadFrameAsync());
        Assert.Equal(2, slow.SupersededFrames);
        slowTransport.Release.SetResult();
        Assert.Equal("L02000I500\n", await slowTransport.ReadFrameAsync()); // already submitted
        Assert.Equal("L07999I250\n", await slowTransport.ReadFrameAsync());
        Assert.Equal("R05000I350\n", await slowTransport.ReadFrameAsync());
    }

    [Fact]
    public async Task Polled_mailbox_drops_old_timeline_expired_and_superseded_non_commands_before_submission()
    {
        var clock = new ManualOutputTime();
        await using var transport = new GatedFrameTransport();
        await using var sink = new PolledTCodeOutputSink(transport, outputPrecision: 4, timeProvider: clock);
        sink.Publish(PolledFrame(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .2, .1)));
        await transport.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sink.Publish(PolledFrame(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .3, .1),
            new("R0", PolledAxisEventKind.Script, .4, .1)));
        sink.Publish(PolledFrame() with { StartsNewTimeline = true });
        sink.Publish(PolledFrame(new PolledAxisEvent("R0", PolledAxisEventKind.Script, .4, .1)));
        sink.Publish(PolledFrame(new PolledAxisEvent("R0", PolledAxisEventKind.Script, .5, null))); // no duration is not I0
        sink.Publish(PolledFrame(new PolledAxisEvent("L0", PolledAxisEventKind.Script, .3, .1)));
        clock.Advance(TimeSpan.FromMilliseconds(300));
        sink.Publish(PolledFrame(new PolledAxisEvent("R0", PolledAxisEventKind.AutoHome, .5, 0)));
        transport.Release.SetResult();
        Assert.Equal("L02000I100\n", await transport.ReadFrameAsync());
        Assert.Equal("R05000I0\n", await transport.ReadFrameAsync()); // explicit zero accepted
        Assert.Equal(4, sink.SupersededFrames);
    }

    private static OutputFrame PolledFrame(params PolledAxisEvent[] events)
        => new(TimeSpan.Zero, new Dictionary<string, double>()) { PolledAxisEvents = events };

    [Fact]
    public void RateLimitedSinkInjectsUpdateRateIntervalIntoInnerSink()
    {
        OutputFrame? captured = null;
        var capture = new ActionSink(f => captured = f);
        using var sink = new RateLimitedOutputSink(capture, updateRateHz: 20);

        sink.Publish(new OutputFrame(TimeSpan.Zero, new Dictionary<string, double> { ["L0"] = 0.5 }));
        Assert.NotNull(captured);
        Assert.Equal(50, captured.IntervalMilliseconds);
    }

    [Fact]
    public async Task TCodeSink_writes_off_engine_thread_and_reports_async_faults()
    {
        await using var transport = new RecordingTransport("async-fake");
        await transport.ConnectAsync();
        await using var sink = new TCodeOutputSink(transport);
        var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.Faulted += exception => fault.TrySetResult(exception);
        transport.FailWrites = true;

        var started = Stopwatch.GetTimestamp();
        sink.Publish(new OutputFrame(TimeSpan.Zero,
            new Dictionary<string, double> { ["L0"] = 0.5 }));
        var elapsed = Stopwatch.GetElapsedTime(started);

        Assert.True(elapsed < TimeSpan.FromMilliseconds(250),
            $"Publish synchronously waited for transport I/O ({elapsed}).");
        var exception = await fault.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsType<TCodeOutputException>(exception);
        Assert.Contains("fake send failure", exception.InnerException?.InnerException?.Message,
            StringComparison.Ordinal);
        Assert.NotNull(sink.LastError);
        Assert.Throws<TCodeOutputException>(() => sink.Publish(new OutputFrame(TimeSpan.Zero,
            new Dictionary<string, double> { ["L0"] = 0.6 })));
    }

    [Fact]
    public async Task TCodeSink_does_not_block_other_engine_sinks_when_transport_is_slow()
    {
        await using var transport = new BlockingWriteTransport("slow-fake",
            new OutputTransportOptions { SendTimeout = TimeSpan.FromSeconds(5) });
        await transport.ConnectAsync();
        await using var sink = new TCodeOutputSink(transport);
        using var engine = new MultiFunPlayer.Application.HeadlessPlayerEngine();
        var recording = new RecordingSink();
        engine.AddSink(sink);
        engine.AddSink(recording);

        var parsed = FunscriptReader.Default.FromText("slow.funscript", "test",
            "{\"actions\":[{\"at\":0,\"pos\":0},{\"at\":1000,\"pos\":100}]}");
        Assert.True(parsed.IsSuccess);
        engine.Load(parsed.Resource);
        engine.Play();
        var started = Stopwatch.GetTimestamp();
        engine.Tick(TimeSpan.FromMilliseconds(500));
        var elapsed = Stopwatch.GetElapsedTime(started);

        Assert.True(elapsed < TimeSpan.FromMilliseconds(250),
            $"A slow target blocked the engine tick ({elapsed}).");
        Assert.Equal(3, recording.Positions.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task Live_TCode_discards_expired_backlog_after_transport_recovers(int blockedSeconds)
    {
        var time = new ManualOutputTime();
        await using var transport = new GatedFrameTransport();
        await using var sink = new TCodeOutputSink(transport, queueCapacity: 3,
            maximumFrameAge: TimeSpan.FromMilliseconds(250), timeProvider: time);
        var first = Pose(0.1);
        var resume = Pose(0.8);
        sink.Publish(first);
        await transport.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        foreach (var sample in new[] { 0.2, 0.3, 0.4, 0.5 })
            sink.Publish(Pose(sample));
        time.Advance(TimeSpan.FromSeconds(blockedSeconds));
        sink.Publish(resume);
        transport.Release.TrySetResult();
        Assert.Equal(TCodeFormatter.Format(first), await transport.ReadFrameAsync()); // Already in flight.
        Assert.Equal(TCodeFormatter.Format(resume), await transport.ReadFrameAsync());
        Assert.Equal(4, sink.SupersededFrames);
        Assert.Null(sink.LastError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task New_timeline_discards_pending_live_frames_before_their_deadline(bool explicitFrame)
    {
        await using var transport = new GatedFrameTransport();
        await using var sink = new TCodeOutputSink(transport, queueCapacity: 5,
            maximumFrameAge: TimeSpan.FromMilliseconds(250), timeProvider: new ManualOutputTime());
        var first = Pose(0.1);
        var resume = Pose(0.8);
        sink.Publish(first);
        await transport.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sink.Publish(Pose(0.2));
        sink.Publish(Pose(0.3));
        // Neither an empty seek frame nor a lost source should emit a pose.
        if (explicitFrame)
            sink.Publish(new OutputFrame(TimeSpan.Zero, new Dictionary<string, double>()) { StartsNewTimeline = true });
        else
            sink.InvalidateTimeline();
        sink.Publish(resume);
        transport.Release.TrySetResult();
        Assert.Equal(TCodeFormatter.Format(first), await transport.ReadFrameAsync());
        Assert.Equal(TCodeFormatter.Format(resume), await transport.ReadFrameAsync());
        Assert.Equal(2, sink.SupersededFrames);
    }

    private static OutputFrame Pose(double value)
        => new(TimeSpan.Zero, new Dictionary<string, double> { ["L0"] = value });

    [Fact]
    public void Rate_limiter_forwards_a_boundary_at_the_same_media_position()
    {
        var frames = new List<OutputFrame>();
        using var sink = new RateLimitedOutputSink(new ActionSink(frames.Add), 20);
        var frame = Pose(0.5);
        sink.Publish(frame);
        sink.Publish(frame);
        sink.Publish(frame with { StartsNewTimeline = true });
        Assert.Equal(2, frames.Count);
        Assert.Equal(1, sink.DroppedFrames);
        Assert.True(frames[1].StartsNewTimeline);
        Assert.Equal(50, frames[1].IntervalMilliseconds);
        sink.InvalidateTimeline();
        sink.Publish(frame);
        Assert.Equal(3, frames.Count);
        Assert.Equal(1, sink.DroppedFrames);
    }

    [Fact]
    public void RateLimitedSink_samples_forward_progress_and_seeks()
    {
        var inner = new RecordingSink();
        var clock = new ManualOutputTime();
        using var sink = new RateLimitedOutputSink(inner, 2, timeProvider: clock);

        sink.Publish(FrameAt(0));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        sink.Publish(FrameAt(0.25));
        clock.Advance(TimeSpan.FromMilliseconds(250));
        sink.Publish(FrameAt(0.5));
        sink.Publish(FrameAt(0.4) with { StartsNewTimeline = true });

        Assert.Equal(new[] { 0d, 0.5d, 0.4d }, inner.Positions);
        Assert.Equal(3, sink.SentFrames);
        Assert.Equal(1, sink.DroppedFrames);
        Assert.Equal(0, sink.FailedFrames);
        Assert.NotNull(sink.LastSentAtUtc);

        static OutputFrame FrameAt(double seconds)
            => new(TimeSpan.FromSeconds(seconds), new Dictionary<string, double> { ["L0"] = seconds });
    }

    [Fact]
    public void RateLimitedSink_tolerates_small_scheduler_jitter_at_the_rate_boundary()
    {
        var inner = new RecordingSink();
        var clock = new ManualOutputTime();
        using var sink = new RateLimitedOutputSink(inner, 20, timeProvider: clock);

        sink.Publish(new OutputFrame(TimeSpan.Zero,
            new Dictionary<string, double> { ["L0"] = 0 }));
        clock.Advance(TimeSpan.FromMilliseconds(46));
        // 46 ms is early by less than the documented 10% scheduler tolerance.
        sink.Publish(new OutputFrame(TimeSpan.FromMilliseconds(46),
            new Dictionary<string, double> { ["L0"] = 0.1 }));
        clock.Advance(TimeSpan.FromMilliseconds(44));
        sink.Publish(new OutputFrame(TimeSpan.FromMilliseconds(90),
            new Dictionary<string, double> { ["L0"] = 0.2 }));

        Assert.Equal(2, sink.SentFrames);
        Assert.Equal(1, sink.DroppedFrames);
    }

    [Fact]
    public void RateLimitedSink_does_not_resample_when_target_rate_covers_source_rate()
    {
        var inner = new RecordingSink();
        using var sink = new RateLimitedOutputSink(inner, updateRateHz: 20, sourceRateHz: 20);

        foreach (var milliseconds in new[] { 0, 46, 90, 136, 180 })
            sink.Publish(new OutputFrame(TimeSpan.FromMilliseconds(milliseconds),
                new Dictionary<string, double> { ["L0"] = milliseconds / 1000d }));

        Assert.Equal(5, sink.SentFrames);
        Assert.Equal(0, sink.DroppedFrames);
        Assert.Equal(5, inner.Positions.Count);
    }

    [Fact]
    public void RateLimitedSink_still_samples_when_target_rate_is_below_source_rate()
    {
        var inner = new RecordingSink();
        var clock = new ManualOutputTime();
        using var sink = new RateLimitedOutputSink(inner, updateRateHz: 10, sourceRateHz: 20, timeProvider: clock);

        sink.Publish(new OutputFrame(TimeSpan.Zero,
            new Dictionary<string, double> { ["L0"] = 0 }));
        clock.Advance(TimeSpan.FromMilliseconds(50));
        sink.Publish(new OutputFrame(TimeSpan.FromMilliseconds(50),
            new Dictionary<string, double> { ["L0"] = 0.05 }));
        clock.Advance(TimeSpan.FromMilliseconds(50));
        sink.Publish(new OutputFrame(TimeSpan.FromMilliseconds(100),
            new Dictionary<string, double> { ["L0"] = 0.1 }));

        Assert.Equal(2, sink.SentFrames);
        Assert.Equal(1, sink.DroppedFrames);
        Assert.Equal(new[] { 0d, 0.1d }, inner.Positions);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(0.5, 20)]
    [InlineData(1, 50)]
    [InlineData(2, 20)]
    [InlineData(2, 30)]
    public void Rate_limiter_uses_target_cadence_independent_of_media_speed(double speed, int rate)
    {
        var frames = new List<OutputFrame>();
        var clock = new ManualOutputTime();
        using var sink = new RateLimitedOutputSink(new ActionSink(frames.Add), rate, 100, clock);
        for (var i = 0; i < 200; i++)
        {
            sink.Publish(Pose(.5) with { Position = TimeSpan.FromMilliseconds(i * 10 * speed), IntervalMilliseconds = 10 });
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }
        Assert.Equal(rate * 2, frames.Count);
        Assert.InRange(frames[0].IntervalMilliseconds!.Value, 1000d / rate - .001, 1000d / rate + .001);
        var intervals = frames.Skip(1).Select(frame => frame.IntervalMilliseconds!.Value).ToArray();
        if (rate == 30)
        {
            Assert.All(intervals, elapsed => Assert.Contains(elapsed, new[] { 30d, 40d }));
            Assert.InRange(intervals.Average(), 32.9, 33.6);
        }
        else
            Assert.All(intervals, elapsed => Assert.Equal(1000d / rate, elapsed));
    }

    [Fact]
    public void Rate_limiter_does_not_send_bursts_or_encode_long_idle_as_movement_duration()
    {
        var clock = new ManualOutputTime();
        var frames = new List<OutputFrame>();
        using var sink = new RateLimitedOutputSink(new ActionSink(frames.Add), 20, 100, clock);
        var frame = Pose(.5) with { IntervalMilliseconds = 10 };
        sink.Publish(frame);
        clock.Advance(TimeSpan.FromMilliseconds(110));
        sink.Publish(frame);
        sink.Publish(frame);
        clock.Advance(TimeSpan.FromSeconds(5));
        sink.Publish(frame);
        Assert.Equal(new double?[] { 50d, 110d, 50d }, frames.Select(f => f.IntervalMilliseconds));
    }

    [Fact]
    public void Integer_decimation_does_not_flip_between_adjacent_source_slots_at_an_early_phase()
    {
        var clock = new ManualOutputTime();
        var frames = new List<OutputFrame>();
        using var sink = new RateLimitedOutputSink(new ActionSink(frames.Add), 50, 100, clock);
        var arrivals = new[] { 0d, 8.01, 18.01, 28.01, 37.99, 48.01, 58.01, 68.01,
            77.99, 88.01, 98.01, 108.01, 117.99, 128.01, 138.01 };
        var previous = 0d;
        foreach (var at in arrivals)
        {
            clock.Advance(TimeSpan.FromMilliseconds(at - previous));
            sink.Publish(Pose(.4) with { Position = TimeSpan.FromMilliseconds(at), IntervalMilliseconds = 10 });
            previous = at;
        }
        Assert.Equal(8, sink.SentFrames);
        Assert.Equal(7, sink.DroppedFrames);
        Assert.All(frames, frame => Assert.InRange(frame.IntervalMilliseconds!.Value, 18, 20.1));
    }

    [Fact]
    public void Integer_decimation_consumes_missed_slots_and_does_not_send_a_catch_up_frame()
    {
        var clock = new ManualOutputTime();
        var frames = new List<OutputFrame>();
        using var sink = new RateLimitedOutputSink(new ActionSink(frames.Add), 50, 100, clock);
        sink.Publish(Pose(.4));
        clock.Advance(TimeSpan.FromMilliseconds(39));
        sink.Publish(Pose(.4));
        clock.Advance(TimeSpan.FromMilliseconds(10));
        sink.Publish(Pose(.4));
        clock.Advance(TimeSpan.FromMilliseconds(10));
        sink.Publish(Pose(.4));
        Assert.Equal(3, frames.Count);
        Assert.Equal(new double?[] { 20, 39, 20 }, frames.Select(f => f.IntervalMilliseconds));
    }

    [Fact]
    public void Rate_limiter_sends_manual_pose_immediately_with_its_requested_interval()
    {
        var clock = new ManualOutputTime();
        var frames = new List<OutputFrame>();
        using var sink = new RateLimitedOutputSink(new ActionSink(frames.Add), 20, 100, clock);
        var frame = Pose(.5) with { IntervalMilliseconds = 10 };
        sink.Publish(frame);
        sink.PublishPose(frame with { IntervalMilliseconds = 123 });
        sink.Publish(frame);
        Assert.Equal(new double?[] { 50, 123 }, frames.Select(x => x.IntervalMilliseconds));
        Assert.True(frames[^1].StartsNewTimeline);
    }

    [Fact]
    public void RateLimitedSink_counts_forward_failures()
    {
        var inner = new ThrowingSink();
        using var sink = new RateLimitedOutputSink(inner, 20);

        Assert.Throws<InvalidOperationException>(() => sink.Publish(
            new OutputFrame(TimeSpan.Zero, new Dictionary<string, double> { ["L0"] = 0.5 })));

        Assert.Equal(0, sink.SentFrames);
        Assert.Equal(0, sink.DroppedFrames);
        Assert.Equal(1, sink.FailedFrames);
        Assert.Null(sink.LastSentAtUtc);
        Assert.Equal("sink failure", sink.LastError);

        var recoverableInner = new RecoverableSink { Fail = true };
        using var recovered = new RateLimitedOutputSink(recoverableInner, 20);
        Assert.Throws<InvalidOperationException>(() => recovered.Publish(
            new OutputFrame(TimeSpan.Zero, new Dictionary<string, double> { ["L0"] = 0.5 })));
        Assert.Equal("recoverable failure", recovered.LastError);
        recoverableInner.Fail = false;
        recovered.Publish(new OutputFrame(TimeSpan.Zero,
            new Dictionary<string, double> { ["L0"] = 0.5 }));
        Assert.Null(recovered.LastError);
    }

    [Fact]
    public async Task BoundedTransportCanRecoverAfter_a_single_write_failure()
    {
        await using var transport = new RecordingTransport("recoverable");
        await transport.ConnectAsync();
        transport.FailWrites = true;

        await Assert.ThrowsAsync<OutputTransportException>(async () =>
            await transport.SendAsync(Encoding.UTF8.GetBytes("first")));

        transport.FailWrites = false;
        await transport.SendAsync(Encoding.UTF8.GetBytes("second"));

        Assert.Equal("second", Assert.Single(transport.Payloads));
        Assert.True(transport.IsConnected);
    }

    [Fact]
    public async Task BoundedTransportReports_connect_timeout()
    {
        await using var transport = new BlockingConnectTransport("connect-timeout",
            new OutputTransportOptions { ConnectTimeout = TimeSpan.FromMilliseconds(30) });

        var exception = await Assert.ThrowsAsync<OutputTransportException>(() => transport.ConnectAsync());

        Assert.Equal("connect", exception.Operation);
    }

    [Fact]
    public async Task BoundedTransportReports_send_timeout()
    {
        await using var transport = new BlockingWriteTransport("send-timeout",
            new OutputTransportOptions { SendTimeout = TimeSpan.FromMilliseconds(30) });
        await transport.ConnectAsync();

        var exception = await Assert.ThrowsAsync<OutputTransportException>(async () =>
            await transport.SendAsync(Encoding.UTF8.GetBytes("blocked")));

        Assert.Equal("send", exception.Operation);
    }

    [Fact]
    public async Task BoundedTransportCan_disconnect_and_reconnect()
    {
        await using var transport = new RecordingTransport("reconnect");
        await transport.ConnectAsync();
        await transport.SendAsync(Encoding.UTF8.GetBytes("one"));
        await transport.DisconnectAsync();
        Assert.False(transport.IsConnected);

        await transport.ConnectAsync();
        await transport.SendAsync(Encoding.UTF8.GetBytes("two"));

        Assert.Equal(["one", "two"], transport.Payloads);
    }

    [Fact]
    public async Task TcpTransport_round_trips_a_payload()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = listener.AcceptTcpClientAsync();
        await using var transport = new TcpOutputTransport("tcp-loopback", "127.0.0.1", port);
        await transport.ConnectAsync();
        using var server = await accepted.WaitAsync(TimeSpan.FromSeconds(2));

        await transport.SendAsync(Encoding.UTF8.GetBytes("L0500\n"));
        var buffer = new byte[32];
        var read = await server.GetStream().ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("L0500\n", Encoding.UTF8.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task TcpTransport_reconnects_after_peer_socket_restart()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var transport = new TcpOutputTransport("tcp-player-restart", "127.0.0.1", port);

        var firstAccepted = listener.AcceptTcpClientAsync();
        await transport.ConnectAsync();
        using var firstPeer = await firstAccepted.WaitAsync(TimeSpan.FromSeconds(2));
        await transport.SendAsync(Encoding.UTF8.GetBytes("first\n"));
        var firstBuffer = new byte[32];
        var firstRead = await firstPeer.GetStream().ReadAsync(firstBuffer).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("first\n", Encoding.UTF8.GetString(firstBuffer, 0, firstRead));

        firstPeer.Client.LingerState = new LingerOption(true, 0);
        firstPeer.Close();
        await transport.DisconnectAsync();

        var secondAccepted = listener.AcceptTcpClientAsync();
        await transport.ConnectAsync();
        using var secondPeer = await secondAccepted.WaitAsync(TimeSpan.FromSeconds(2));
        await transport.SendAsync(Encoding.UTF8.GetBytes("second\n"));
        var secondBuffer = new byte[32];
        var secondRead = await secondPeer.GetStream().ReadAsync(secondBuffer).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("second\n", Encoding.UTF8.GetString(secondBuffer, 0, secondRead));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("localhost", false)]
    [InlineData("::1", true)]
    public async Task UdpTransport_round_trips_a_payload(string host, bool ipv6)
    {
        if (ipv6 && !Socket.OSSupportsIPv6)
            return;
        using var receiver = new UdpClient(new IPEndPoint(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0));
        var port = ((IPEndPoint)receiver.Client.LocalEndPoint!).Port;
        await using var transport = new UdpOutputTransport("udp-loopback", host, port);
        await transport.ConnectAsync();

        await transport.SendAsync(Encoding.UTF8.GetBytes("R20750\n"));
        var packet = await receiver.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("R20750\n", Encoding.UTF8.GetString(packet.Buffer));
    }

    [Fact]
    public async Task WebSocketTransport_round_trips_a_payload()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[1024];
            var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            received.TrySetResult(Encoding.UTF8.GetString(buffer, 0, result.Count));
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "test", CancellationToken.None);
        });

        await app.StartAsync();
        try
        {
            await using var transport = new WebSocketOutputTransport(
                "websocket-loopback", new Uri($"ws://127.0.0.1:{port}/output"));
            await transport.ConnectAsync();
            await transport.SendAsync(Encoding.UTF8.GetBytes("L0500\n"));

            Assert.Equal("L0500\n", await received.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            await transport.DisconnectAsync();
            Assert.False(transport.IsConnected);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task WebSocketTransport_reconnects_after_peer_restart()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        var firstReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectionNumber = 0;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[1024];
            var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            var payload = Encoding.UTF8.GetString(buffer, 0, result.Count);
            if (Interlocked.Increment(ref connectionNumber) == 1)
            {
                firstReceived.TrySetResult(payload);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "player-restart", CancellationToken.None);
                firstClosed.TrySetResult(true);
            }
            else
            {
                secondReceived.TrySetResult(payload);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test", CancellationToken.None);
            }
        });

        await app.StartAsync();
        try
        {
            await using var transport = new WebSocketOutputTransport(
                "websocket-player-restart", new Uri($"ws://127.0.0.1:{port}/output"));
            await transport.ConnectAsync();
            await transport.SendAsync(Encoding.UTF8.GetBytes("first\n"));
            Assert.Equal("first\n", await firstReceived.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            await firstClosed.Task.WaitAsync(TimeSpan.FromSeconds(2));

            await transport.DisconnectAsync();
            await transport.ConnectAsync();
            await transport.SendAsync(Encoding.UTF8.GetBytes("second\n"));

            Assert.Equal("second\n", await secondReceived.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void LinuxSerialEnumeratorUsesStableByIdNames()
    {
        using var temp = new TemporaryDirectory();
        var device = Path.Combine(temp.Path, "ttyACM0");
        File.WriteAllText(device, string.Empty);
        var link = Path.Combine(temp.Path, "usb-MultiFunPlayer_0001-if00");
        File.CreateSymbolicLink(link, device);

        var ports = new LinuxSerialPortEnumerator(temp.Path).Enumerate();

        var port = Assert.Single(ports);
        Assert.Equal("usb-MultiFunPlayer_0001-if00", port.StableId);
        Assert.Equal(link, port.DevicePath);
        Assert.Equal(device, port.LinkTarget);

        File.Delete(link);
        Assert.Empty(new LinuxSerialPortEnumerator(temp.Path).Enumerate());
    }

    [Fact]
    public void StorageOptionsReadsPersistentKeyRootAliases()
    {
        var options = StorageOptions.FromEnvironment(new Dictionary<string, string?>
        {
            ["MFP_KEYS_PATH"] = "/var/lib/mfp/keys",
        });

        Assert.Equal("/var/lib/mfp/keys", options.KeysRoot);
    }

    [Fact]
    public void StorageOptionsToleratesEnvironmentKeysThatDifferOnlyByCase()
    {
        const string upperKey = "MFP_STORAGE_CASE_COLLISION_TEST";
        const string lowerKey = "mfp_storage_case_collision_test";
        var previousUpper = Environment.GetEnvironmentVariable(upperKey);
        var previousLower = Environment.GetEnvironmentVariable(lowerKey);
        try
        {
            Environment.SetEnvironmentVariable(upperKey, "upper");
            Environment.SetEnvironmentVariable(lowerKey, "lower");

            var options = StorageOptions.FromEnvironment();

            Assert.NotNull(options);
        }
        finally
        {
            Environment.SetEnvironmentVariable(upperKey, previousUpper);
            Environment.SetEnvironmentVariable(lowerKey, previousLower);
        }
    }

    [Fact]
    public async Task SerialTransportKeepsStableDevicePathAndValidatesLineSettings()
    {
        var settings = new SerialPortSettings
        {
            BaudRate = 230400,
            Parity = Parity.Even,
            DataBits = 7,
            StopBits = StopBits.Two,
            DtrEnable = true,
        };

        await using var transport = new SerialOutputTransport("serial-test",
            "/dev/serial/by-id/usb-MultiFunPlayer_0001-if00", settings);

        Assert.Equal("/dev/serial/by-id/usb-MultiFunPlayer_0001-if00", transport.DevicePath);
        Assert.Equal(230400, transport.Settings.BaudRate);
        Assert.Equal(Parity.Even, transport.Settings.Parity);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SerialPortSettings { DataBits = 9 }.Validate());
    }

    [Fact]
    public async Task SerialTransportWritesToLinuxPseudoTerminal()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var terminal = LinuxPseudoTerminal.Create();
        await using var transport = new SerialOutputTransport("serial-pty",
            terminal.SlavePath, new SerialPortSettings { BaudRate = 115200 });
        await transport.ConnectAsync();

        var buffer = new byte[64];
        var read = terminal.Master.ReadAsync(buffer).AsTask();
        await transport.SendAsync(Encoding.UTF8.GetBytes("L0500\n"));

        var count = await read.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("L0500\n", Encoding.UTF8.GetString(buffer, 0, count));
    }

    [Fact]
    public async Task OfsWebSocketAdapter_round_trips_observed_events_and_commands()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        var commands = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var payload = "{\"type\":\"event\",\"name\":\"media_change\",\"data\":{\"path\":\"demo.mp4\"}}";
            var bytes = Encoding.UTF8.GetBytes(payload);
            var split = bytes.Length / 2;
            await socket.SendAsync(bytes.AsMemory(0, split), WebSocketMessageType.Text, false, CancellationToken.None);
            await socket.SendAsync(bytes.AsMemory(split), WebSocketMessageType.Text, true, CancellationToken.None);
            await SendAsync(socket,
                "{\"type\":\"event\",\"name\":\"play_change\",\"data\":{\"playing\":true}}");
            await SendAsync(socket,
                "{\"type\":\"event\",\"name\":\"duration_change\",\"data\":{\"duration\":12.5}}");
            await SendAsync(socket,
                "{\"type\":\"event\",\"name\":\"time_change\",\"data\":{\"time\":2.25}}");
            await SendAsync(socket,
                "{\"type\":\"event\",\"name\":\"playbackspeed_change\",\"data\":{\"speed\":1.25}}");
            await SendAsync(socket,
                "{\"type\":\"event\",\"name\":\"funscript_change\",\"data\":{\"name\":\"L0\",\"funscript\":{\"actions\":[]}}}");
            await SendAsync(socket,
                "{\"type\":\"event\",\"name\":\"unknown_future_event\",\"data\":{}}");

            var receivedCommands = new string[2];
            for (var index = 0; index < receivedCommands.Length; index++)
            {
                var buffer = new byte[4096];
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                receivedCommands[index] = Encoding.UTF8.GetString(buffer, 0, result.Count);
            }
            commands.TrySetResult(receivedCommands);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "test", CancellationToken.None);
        });

        await app.StartAsync();
        try
        {
            await using var adapter = new OfsWebSocketMediaAdapter(
                new Uri($"ws://127.0.0.1:{port}/ofs"),
                new OfsWebSocketAdapterOptions { ConnectTimeout = TimeSpan.FromSeconds(2) });
            var events = new List<OfsMediaEvent>();
            var allEvents = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            adapter.MessageReceived += message =>
            {
                lock (events)
                {
                    events.Add(message);
                    if (events.Count >= 7)
                        allEvents.TrySetResult();
                }
            };

            await adapter.ConnectAsync();
            await adapter.SendPlayAsync(false);
            await adapter.SendPlaybackSpeedAsync(1.5);
            await allEvents.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var state = adapter.Current;
            Assert.Equal("demo.mp4", state.Path);
            Assert.True(state.Playing);
            Assert.Equal(TimeSpan.FromSeconds(12.5), state.Duration);
            Assert.Equal(TimeSpan.FromSeconds(2.25), state.Position);
            Assert.Equal(1.25, state.PlaybackSpeed);
            Assert.Contains(events, message => message.Kind == OfsMediaEventKind.FunscriptChanged
                && message.ScriptName == "L0.funscript"
                && message.FunscriptJson == "{\"actions\":[]}");
            Assert.Contains(events, message => message.Kind == OfsMediaEventKind.ProtocolError);

            var commandPayloads = await commands.Task.WaitAsync(TimeSpan.FromSeconds(2));
            using var playCommand = JsonDocument.Parse(commandPayloads[0]);
            Assert.Equal("command", playCommand.RootElement.GetProperty("type").GetString());
            Assert.Equal("change_play", playCommand.RootElement.GetProperty("name").GetString());
            Assert.False(playCommand.RootElement.GetProperty("data").GetProperty("playing").GetBoolean());
            using var speedCommand = JsonDocument.Parse(commandPayloads[1]);
            Assert.Equal("command", speedCommand.RootElement.GetProperty("type").GetString());
            Assert.Equal("change_playbackspeed", speedCommand.RootElement.GetProperty("name").GetString());
            Assert.Equal(1.5, speedCommand.RootElement.GetProperty("data").GetProperty("speed").GetDouble());
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }

        static Task SendAsync(WebSocket socket, string message)
            => socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true,
                CancellationToken.None);
    }

    [Fact]
    public async Task OfsWebSocketAdapter_rejects_oversized_and_malformed_messages_without_throwing()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.SendAsync(Encoding.UTF8.GetBytes("{not-json"), WebSocketMessageType.Text, true,
                CancellationToken.None);
            await socket.SendAsync(Encoding.UTF8.GetBytes(new string('x', 4097)), WebSocketMessageType.Text, true,
                CancellationToken.None);
            await Task.Delay(100);
        });

        await app.StartAsync();
        try
        {
            await using var adapter = new OfsWebSocketMediaAdapter(
                new Uri($"ws://127.0.0.1:{port}/ofs"),
                new OfsWebSocketAdapterOptions
                {
                    ConnectTimeout = TimeSpan.FromSeconds(2),
                    MaxMessageBytes = 4096,
                    ReceiveBufferBytes = 1024
                });
            var errors = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            adapter.MessageReceived += message =>
            {
                if (message.Kind == OfsMediaEventKind.ProtocolError)
                    errors.TrySetResult();
            };

            await adapter.ConnectAsync();
            await errors.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(adapter.LastError);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(NetworkMediaSourceKind.Emby, "X-Emby-Token")]
    [InlineData(NetworkMediaSourceKind.Jellyfin, "X-Emby-Token")]
    public async Task NetworkMediaAdapter_reads_json_clock_and_sends_controls(
        NetworkMediaSourceKind kind, string authHeader)
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var commands = new List<string>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.Run(async context =>
        {
            if (!string.IsNullOrEmpty(context.Request.Headers[authHeader])
                && context.Request.Headers[authHeader] != "test-token")
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            switch (context.Request.Path.Value)
            {
                case "/System/Ping":
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{}");
                    break;
                case "/Sessions":
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("[{\"Id\":\"session-1\",\"DeviceId\":\"browser-1\",\"PlayState\":{\"PositionTicks\":25000000,\"IsPaused\":false,\"PlaybackRate\":1},\"NowPlayingItem\":{\"Id\":\"item-1\",\"Path\":\"/media/demo.mp4\",\"RunTimeTicks\":120000000}}]");
                    break;
                case "/Sessions/session-1/Playing/Pause":
                case "/Sessions/session-1/Playing/Seek":
                    commands.Add(context.Request.Path + context.Request.QueryString);
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    break;
                default:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    break;
            }
        });

        await app.StartAsync();
        try
        {
            await using var adapter = new NetworkMediaSourceAdapter(kind,
                new Uri($"http://127.0.0.1:{port}/"), "test-token", "browser-1",
                options: new NetworkMediaSourceAdapterOptions
                {
                    PollInterval = TimeSpan.FromMilliseconds(100),
                    ConnectTimeout = TimeSpan.FromSeconds(2),
                    RequestTimeout = TimeSpan.FromSeconds(2)
                });
            await adapter.ConnectAsync();
            Assert.True(adapter.IsConnected);
            Assert.Equal("/media/demo.mp4", adapter.Current.Path);
            Assert.True(adapter.Current.Playing);
            Assert.Equal(TimeSpan.FromSeconds(2.5), adapter.Current.Position);
            Assert.Equal(TimeSpan.FromSeconds(12), adapter.Current.Duration);
            Assert.Equal("session-1", adapter.Current.SessionId);

            await adapter.SendPlayAsync(false);
            await adapter.SendSeekAsync(TimeSpan.FromSeconds(3));
            Assert.Contains(commands, command => command.EndsWith("/Pause", StringComparison.Ordinal));
            Assert.Contains(commands, command => command.Contains("SeekPositionTicks=30000000", StringComparison.Ordinal));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task NetworkMediaAdapter_reads_plex_timeline_metadata_and_commands()
    {
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var commands = new List<string>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        app.Run(async context =>
        {
            if (context.Request.Path == "/player/timeline/poll")
            {
                context.Response.ContentType = "application/xml";
                await context.Response.WriteAsync("<MediaContainer><Timeline type=\"movie\" key=\"/library/metadata/1\" state=\"playing\" time=\"2500\" duration=\"12000\" rate=\"1\" machineIdentifier=\"client-1\" /></MediaContainer>");
            }
            else if (context.Request.Path == "/library/metadata/1")
            {
                context.Response.ContentType = "application/xml";
                await context.Response.WriteAsync("<MediaContainer><Video><Media><Part duration=\"12000\" file=\"/media/plex-demo.mp4\" /></Media></Video></MediaContainer>");
            }
            else if (context.Request.Path == "/clients")
            {
                context.Response.ContentType = "application/xml";
                await context.Response.WriteAsync("<MediaContainer />");
            }
            else if (context.Request.Path.StartsWithSegments("/player/playback"))
            {
                commands.Add(context.Request.Path + context.Request.QueryString);
                context.Response.ContentType = "application/xml";
                await context.Response.WriteAsync("<MediaContainer />");
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
            }
        });

        await app.StartAsync();
        try
        {
            await using var adapter = new NetworkMediaSourceAdapter(NetworkMediaSourceKind.Plex,
                new Uri($"http://127.0.0.1:{port}/"), "plex-token", "client-1",
                options: new NetworkMediaSourceAdapterOptions
                {
                    PollInterval = TimeSpan.FromMilliseconds(100),
                    ConnectTimeout = TimeSpan.FromSeconds(2),
                    RequestTimeout = TimeSpan.FromSeconds(2)
                });
            await adapter.ConnectAsync();
            Assert.True(adapter.IsConnected);
            Assert.Equal("/media/plex-demo.mp4", adapter.Current.Path);
            Assert.Equal(TimeSpan.FromSeconds(2.5), adapter.Current.Position);
            Assert.Equal(TimeSpan.FromSeconds(12), adapter.Current.Duration);
            Assert.Equal("movie", adapter.Current.ContentType);

            await adapter.SendPlayAsync(false);
            await adapter.SendSeekAsync(TimeSpan.FromSeconds(4));
            Assert.Contains(commands, command => command.Contains("/player/playback/pause", StringComparison.Ordinal));
            Assert.Contains(commands, command => command.Contains("offset=4000", StringComparison.Ordinal));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task NetworkMediaAdapter_reads_vlc_status_and_playlist_and_sends_commands()
    {
        var handler = new RecordingHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/requests/status.json" when request.RequestUri.Query.Length == 0
                => JsonResponse("{\"apiversion\":4,\"state\":\"playing\",\"currentplid\":7,\"length\":12,\"time\":2.5,\"rate\":1}"),
            "/requests/playlist.json"
                => JsonResponse("{\"children\":[{\"type\":\"leaf\",\"current\":\"current\",\"uri\":\"file:///media/vlc-demo.mp4\"}]}"),
            "/requests/status.json" when request.RequestUri.Query.Contains("command=", StringComparison.Ordinal)
                => JsonResponse("{}"),
            _ => NotFoundResponse()
        });

        await using var adapter = new NetworkMediaSourceAdapter(NetworkMediaSourceKind.Vlc,
            new Uri("http://media.test/"), "vlc-password", "vlc-client", handler,
            new NetworkMediaSourceAdapterOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(100),
                ConnectTimeout = TimeSpan.FromSeconds(2),
                RequestTimeout = TimeSpan.FromSeconds(2)
            });
        await adapter.ConnectAsync();

        Assert.True(adapter.IsConnected);
        Assert.Equal("/media/vlc-demo.mp4", adapter.Current.Path);
        Assert.True(adapter.Current.Playing);
        Assert.Equal(TimeSpan.FromSeconds(2.5), adapter.Current.Position);
        Assert.Equal(TimeSpan.FromSeconds(12), adapter.Current.Duration);
        Assert.Equal("7", adapter.Current.MediaId);
        Assert.Contains(handler.Requests, request => request.Headers.Authorization?.Scheme == "Basic");

        await adapter.SendPlayAsync(false);
        await adapter.SendSeekAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(handler.Requests, request => request.RequestUri!.Query.Contains("command=pl_forcepause", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, request => request.RequestUri!.Query.Contains("command=seek", StringComparison.Ordinal)
            && request.RequestUri.Query.Contains("val=3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NetworkMediaAdapter_reads_mpc_variables_and_sends_commands()
    {
        var handler = new RecordingHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>MPC-HC</html>", Encoding.UTF8, "text/html")
            },
            "/variables.html" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "<html><p id=\"state\">2</p><p id=\"filepath\">/media/mpc-demo.mp4</p><p id=\"duration\">12000</p><p id=\"position\">2500</p><p id=\"playbackrate\">1,25</p></html>",
                    Encoding.UTF8, "text/html")
            },
            "/command.html" => new HttpResponseMessage(HttpStatusCode.OK),
            _ => NotFoundResponse()
        });

        await using var adapter = new NetworkMediaSourceAdapter(NetworkMediaSourceKind.Mpc,
            new Uri("http://media.test/"), null, "mpc-client", handler,
            new NetworkMediaSourceAdapterOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(100),
                ConnectTimeout = TimeSpan.FromSeconds(2),
                RequestTimeout = TimeSpan.FromSeconds(2)
            });
        await adapter.ConnectAsync();

        Assert.True(adapter.IsConnected);
        Assert.Equal("/media/mpc-demo.mp4", adapter.Current.Path);
        Assert.True(adapter.Current.Playing);
        Assert.Equal(TimeSpan.FromSeconds(2.5), adapter.Current.Position);
        Assert.Equal(TimeSpan.FromSeconds(12), adapter.Current.Duration);
        Assert.Equal(1.25, adapter.Current.PlaybackSpeed);

        await adapter.SendPlayAsync(false);
        await adapter.SendSeekAsync(TimeSpan.FromSeconds(4));
        Assert.Contains(handler.Requests, request => request.RequestUri!.Query.Contains("wm_command=888", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, request => request.RequestUri!.Query.Contains("wm_command=-1", StringComparison.Ordinal)
            && request.RequestUri.Query.Contains("position=00%3A00%3A04", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NetworkMediaAdapter_reconnects_after_remote_player_restart()
    {
        var handler = new FlakyVlcHttpHandler();
        await using var adapter = new NetworkMediaSourceAdapter(NetworkMediaSourceKind.Vlc,
            new Uri("http://media.test/"), null, "vlc-client", handler,
            new NetworkMediaSourceAdapterOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(100),
                ConnectTimeout = TimeSpan.FromSeconds(2),
                RequestTimeout = TimeSpan.FromSeconds(2)
            });
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.ConnectionStateChanged += state =>
        {
            if (state == NetworkMediaConnectionState.Faulted)
                faulted.TrySetResult();
        };

        await adapter.ConnectAsync();
        Assert.True(adapter.IsConnected);
        handler.FailStatus = true;
        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(NetworkMediaConnectionState.Faulted, adapter.ConnectionState);

        handler.FailStatus = false;
        await adapter.ConnectAsync();
        Assert.True(adapter.IsConnected);
        Assert.Equal("/media/restarted.mp4", adapter.Current.Path);
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotFoundResponse()
        => new(HttpStatusCode.NotFound);

    [Fact]
    public void ConfigurationMigrationExtractsPortableFieldsAndDropsSecrets()
    {
        var result = new ConfigurationMigrationService().Read(
            "{\"ConfigVersion\":44,\"Device\":{\"SelectedDevice\":\"TCode-0.3\",\"Devices\":[{\"Name\":\"TCode-0.3\",\"Axes\":[{\"Name\":\"L0\",\"Enabled\":true,\"DefaultValue\":1.4}]}]},\"OutputTarget\":{\"Items\":[{\"Type\":\"TcpOutputTarget\",\"Endpoint\":\"host:9000\",\"Enabled\":true,\"ApiKey\":\"do-not-copy\"}]},\"MediaSource\":{\"Selected\":\"Internal\",\"RemoteEndpoint\":\"C:\\\\Media\\\\Root\"}}");

        Assert.True(result.Success);
        Assert.NotNull(result.Configuration);
        Assert.Equal(44, result.Configuration!.SourceConfigVersion);
        Assert.Equal("TCode-0.3", result.Configuration.SelectedDevice);
        var axis = Assert.Single(result.Configuration.Axes);
        Assert.Equal(1, axis.DefaultValue);
        Assert.Equal("tcp", Assert.Single(result.Configuration.Outputs).Protocol);
        Assert.Equal("C:/Media/Root", Assert.Single(result.Configuration.MediaSources).Endpoint);
        Assert.NotEmpty(result.Configuration.Warnings);
    }

    [Theory]
    [InlineData("ws://user:omission-canary@output.example.invalid/live")]
    [InlineData("user:omission-canary@output.example.invalid:9000")]
    [InlineData("https://media.example.invalid/?Api%4bey=omission-canary")]
    [InlineData("https://media.example.invalid/#omission-canary")]
    public void Migration_omits_credential_bearing_endpoint_shapes_from_outputs_and_media(string endpoint)
    {
        var result = new ConfigurationMigrationService().Read(JsonSerializer.Serialize(new
        {
            OutputTarget = new { Items = new[] { new { Type = "WebSocketOutputTarget", Endpoint = endpoint } } },
            MediaSource = new { Selected = "Jellyfin", RemoteEndpoint = endpoint }
        }));
        Assert.True(result.Success);
        var report = Assert.IsType<MigratedConfiguration>(result.Configuration);
        Assert.Null(Assert.Single(report.Outputs).Endpoint);
        Assert.Null(Assert.Single(report.MediaSources).Endpoint);
        Assert.All(report.Warnings, warning => Assert.Contains("endpoint", warning));
        Assert.Equal(2, report.Warnings.Count);
        Assert.DoesNotContain("omission-canary", JsonSerializer.Serialize(report));
    }

    [Theory]
    [InlineData("ws://output.example.invalid/live")]
    [InlineData("[::1]:8081")]
    [InlineData("/dev/serial/by-id/device")]
    [InlineData("/var/fixture/path@name.funscript")]
    public void Migration_preserves_plain_endpoints_and_paths(string endpoint)
    {
        var result = new ConfigurationMigrationService().Read(JsonSerializer.Serialize(new
        {
            OutputTarget = new { Items = new[] { new { Type = "SerialOutputTarget", Endpoint = endpoint } } }
        }));
        Assert.True(result.Success);
        var report = Assert.IsType<MigratedConfiguration>(result.Configuration);
        Assert.Equal(endpoint, Assert.Single(report.Outputs).Endpoint);
        Assert.Empty(report.Warnings);
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData("4", 4)]
    [InlineData("0", null)]
    [InlineData("9", null)]
    [InlineData("\"bad\"", null)]
    public void Migration_records_only_valid_selected_device_precision(string precision, int? expected)
    {
        var result = new ConfigurationMigrationService().Read($$"""
            { "Device": { "SelectedDevice": "chosen", "Devices": [
              { "Name": "other", "OutputPrecision": 5 },
              { "Name": "chosen", "OutputPrecision": {{precision}} }
            ] } }
            """);
        Assert.True(result.Success);
        Assert.Equal(expected, result.Configuration!.SelectedDeviceOutputPrecision);
        Assert.Equal(!expected.HasValue, result.Configuration.Warnings.Any(warning => warning.Contains("precision")));
    }

    [Fact]
    public void ConfigurationMigrationRejectsMalformedJsonWithoutThrowing()
    {
        var result = new ConfigurationMigrationService().Read("not-json");

        Assert.False(result.Success);
        Assert.Null(result.Configuration);
        Assert.NotNull(result.Error);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("42")]
    public void ConfigurationMigrationRejectsNonObjectRootsWithoutThrowing(string json)
    {
        var result = new ConfigurationMigrationService().Read(json);

        Assert.False(result.Success);
        Assert.Null(result.Configuration);
        Assert.Contains("object", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConfigurationMigrationReadIsDeterministicAndDoesNotMutateInput()
    {
        const string json = "{\"ConfigVersion\":7,\"Device\":{\"SelectedDevice\":\"TCode\",\"Devices\":[{\"Name\":\"TCode\",\"Axes\":[{\"Name\":\"L0\",\"Enabled\":true,\"DefaultValue\":0.25}]}]},\"ScriptRoots\":[\"C:\\\\Media\\\\Scripts\"]}";

        var first = new ConfigurationMigrationService().Read(json);
        var second = new ConfigurationMigrationService().Read(json);

        Assert.True(first.Success);
        Assert.Equal(JsonSerializer.Serialize(first.Configuration),
            JsonSerializer.Serialize(second.Configuration));
        Assert.Contains("C:\\\\Media", json, StringComparison.Ordinal);
    }

    private sealed record SampleSettings(string Name, int Count);

    private sealed class RecordingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(responder(request));
        }
    }

    private sealed class FlakyVlcHttpHandler : HttpMessageHandler
    {
        public bool FailStatus { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (FailStatus && path == "/requests/status.json")
                throw new HttpRequestException("simulated remote player restart");
            return Task.FromResult(path switch
            {
                "/requests/status.json" => JsonResponse("{\"apiversion\":4,\"state\":\"playing\",\"currentplid\":9,\"length\":12,\"time\":1.5,\"rate\":1}"),
                "/requests/playlist.json" => JsonResponse("{\"children\":[{\"type\":\"leaf\",\"current\":\"current\",\"uri\":\"file:///media/restarted.mp4\"}]}"),
                _ => NotFoundResponse()
            });
        }
    }

    private sealed class ActionSink(Action<OutputFrame> action) : IOutputSink
    {
        public void Publish(OutputFrame frame) => action(frame);
    }

    private sealed class RecordingSink : IOutputSink
    {
        public List<double> Positions { get; } = [];

        public void Publish(OutputFrame frame) => Positions.Add(frame.Position.TotalSeconds);
    }

    private sealed class ThrowingSink : IOutputSink
    {
        public void Publish(OutputFrame frame) => throw new InvalidOperationException("sink failure");
    }

    private sealed class RecoverableSink : IOutputSink
    {
        public bool Fail { get; set; }

        public void Publish(OutputFrame frame)
        {
            if (Fail)
                throw new InvalidOperationException("recoverable failure");
        }
    }

    private sealed class RecordingTransport(string id) : BoundedOutputTransport(id)
    {
        public List<string> Payloads { get; } = [];
        public bool FailWrites { get; set; }

        protected override Task ConnectCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override ValueTask SendCoreAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            if (FailWrites)
                throw new IOException("fake send failure");
            Payloads.Add(Encoding.UTF8.GetString(payload.Span));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ManualOutputTime : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref _timestamp, delta.Ticks);
    }

    private sealed class GatedFrameTransport : IOutputTransport
    {
        private readonly System.Threading.Channels.Channel<string> _writes =
            System.Threading.Channels.Channel.CreateUnbounded<string>();
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id => "gated-test";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            if (FirstStarted.TrySetResult())
                await Release.Task.WaitAsync(cancellationToken);
            await _writes.Writer.WriteAsync(Encoding.UTF8.GetString(payload.Span), cancellationToken);
        }
        public Task<string> ReadFrameAsync() => _writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    private sealed class BlockingConnectTransport(string id, OutputTransportOptions options)
        : BoundedOutputTransport(id, options)
    {
        protected override async Task ConnectCoreAsync(CancellationToken cancellationToken)
            => await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

        protected override ValueTask SendCoreAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    private sealed class BlockingWriteTransport(string id, OutputTransportOptions options)
        : BoundedOutputTransport(id, options)
    {
        protected override Task ConnectCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override async ValueTask SendCoreAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
            => await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mfp-infra-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }

    private sealed class LinuxPseudoTerminal : IDisposable
    {
        private const int OReadWrite = 2;
        private const int ONoControllingTerminal = 0x100;

        private LinuxPseudoTerminal(FileStream master, string slavePath)
        {
            Master = master;
            SlavePath = slavePath;
        }

        public FileStream Master { get; }
        public string SlavePath { get; }

        public static LinuxPseudoTerminal Create()
        {
            var descriptor = PosixOpenPt(OReadWrite | ONoControllingTerminal);
            if (descriptor < 0)
                throw new IOException($"posix_openpt failed: {Marshal.GetLastWin32Error()}");

            try
            {
                if (GrantPt(descriptor) != 0 || UnlockPt(descriptor) != 0)
                    throw new IOException($"PTY setup failed: {Marshal.GetLastWin32Error()}");
                var name = PtsName(descriptor);
                if (name == IntPtr.Zero)
                    throw new IOException($"ptsname failed: {Marshal.GetLastWin32Error()}");
                var slavePath = Marshal.PtrToStringAnsi(name);
                if (string.IsNullOrWhiteSpace(slavePath))
                    throw new IOException("PTY slave path was empty.");
                var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
                var master = new FileStream(handle, FileAccess.ReadWrite, 4096, isAsync: false);
                return new LinuxPseudoTerminal(master, slavePath);
            }
            catch
            {
                Close(descriptor);
                throw;
            }
        }

        public void Dispose() => Master.Dispose();

        [DllImport("libc", EntryPoint = "posix_openpt", SetLastError = true)]
        private static extern int PosixOpenPt(int flags);

        [DllImport("libc", EntryPoint = "grantpt", SetLastError = true)]
        private static extern int GrantPt(int descriptor);

        [DllImport("libc", EntryPoint = "unlockpt", SetLastError = true)]
        private static extern int UnlockPt(int descriptor);

        [DllImport("libc", EntryPoint = "ptsname", SetLastError = true)]
        private static extern IntPtr PtsName(int descriptor);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int Close(int descriptor);
    }
}
