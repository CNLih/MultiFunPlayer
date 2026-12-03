using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Script;

namespace MultiFunPlayer.Application.Tests;

public sealed class EngineTests
{
    [Fact]
    public void IdleTicksDoNotAllocateSnapshotsOrRepublishOutputButCommandsStillDo()
    {
        using var engine = new HeadlessPlayerEngine(new FakeClock());
        var sink = new RecordingSink();
        engine.AddSink(sink);
        var empty = engine.Current;
        Assert.Same(empty, engine.Tick());
        Assert.Empty(sink.Frames);
        engine.Load(new AxisScript("L0", Resource("stroke", [new(0, 0), new(2, 1)])));
        var ready = engine.Current;
        for (var index = 0; index < 100; index++) Assert.Same(ready, engine.Tick());
        Assert.Single(sink.Frames);
        engine.Play();
        engine.Pause();
        var paused = engine.Current;
        var sent = sink.Frames.Count;
        for (var index = 0; index < 100; index++) Assert.Same(paused, engine.Tick());
        Assert.Equal(sent, sink.Frames.Count);
        engine.Seek(TimeSpan.FromSeconds(1));
        Assert.Equal(sent + 1, sink.Frames.Count);
        Assert.Equal(0.5, sink.Frames[^1].Values["L0"], precision: 10);
    }

    [Fact]
    public void ConfigurationSnapshotsRemainStableWhenPoliciesChange()
    {
        using var engine = new HeadlessPlayerEngine();
        engine.SetAxisConfiguration(new AxisConfiguration("L0", Minimum: 0.1));
        var before = engine.AxisConfigurations;
        Assert.Same(before, engine.AxisConfigurations);
        engine.SetAxisConfiguration(new AxisConfiguration("L0", Minimum: 0.2));
        Assert.Equal(0.1, before["L0"].Minimum);
        Assert.Equal(0.2, engine.AxisConfigurations["L0"].Minimum);
    }

    [Fact]
    public void ExplicitTicksProduceInterpolatedValuesWithoutWaiting()
    {
        using var engine = new HeadlessPlayerEngine(new FakeClock());
        var sink = new RecordingSink();
        engine.AddSink(sink);
        engine.Load(new AxisScript("L0", Resource("stroke", [new(0, 0), new(1, 1)])));
        engine.Play();

        var snapshot = engine.Tick(TimeSpan.FromMilliseconds(500));

        Assert.Equal(PlayerState.Playing, snapshot.State);
        Assert.Equal(0.5, snapshot.Values["L0"], precision: 10);
        Assert.Equal(0.5, sink.Frames[^1].Values["L0"], precision: 10);
    }

    [Fact]
    public void InjectedClockAdvancesWhilePlayingAndPausesDeterministically()
    {
        var clock = new FakeClock();
        using var engine = new HeadlessPlayerEngine(clock);
        engine.Load(new AxisScript("L0", Resource("stroke", [new(0, 0), new(2, 1)])));
        engine.Play();

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, engine.Tick().Position.TotalSeconds, precision: 10);
        engine.Pause();
        clock.Advance(TimeSpan.FromSeconds(3));

        Assert.Equal(1, engine.Tick().Position.TotalSeconds, precision: 10);
        engine.Seek(TimeSpan.FromMilliseconds(250));
        Assert.Equal(0.25, engine.Position.TotalSeconds, precision: 10);
    }

    [Fact]
    public void ReachingDurationPublishesCompletedState()
    {
        using var engine = new HeadlessPlayerEngine(new FakeClock());
        engine.Load(new AxisScript("L0", Resource("stroke", [new(0, 0), new(1, 1)])));
        engine.Play();

        var snapshot = engine.Tick(TimeSpan.FromSeconds(2));

        Assert.Equal(PlayerState.Completed, snapshot.State);
        Assert.Equal(1, snapshot.Position.TotalSeconds, precision: 10);
        Assert.Equal(1, snapshot.Values["L0"], precision: 10);
    }

    [Fact]
    public void AFailingSinkDoesNotPreventOtherSinksOrSnapshotEvents()
    {
        using var engine = new HeadlessPlayerEngine(new FakeClock());
        var recording = new RecordingSink();
        var failures = 0;
        var snapshots = 0;
        engine.AddSink(new ThrowingSink());
        engine.AddSink(recording);
        engine.SinkFailed += (_, _) => failures++;
        engine.SnapshotChanged += (_, _) => snapshots++;
        engine.Load(new AxisScript("L0", Resource("stroke", [new(0, 0), new(1, 1)])));
        engine.Play();
        engine.Tick(TimeSpan.FromMilliseconds(100));

        Assert.Equal(3, snapshots);
        Assert.Equal(3, failures);
        Assert.Equal(3, recording.Frames.Count);
    }

    [Fact]
    public void AxisConfigurationIsAppliedToEvaluatedOutput()
    {
        using var engine = new HeadlessPlayerEngine(new FakeClock());
        engine.Load(new AxisScript("L0", Resource("stroke", [new(0, 0.25), new(1, 0.75)])));
        engine.SetAxisConfiguration(new AxisConfiguration("L0",
            Minimum: 0.2, Maximum: 0.6, Inverted: true,
            Interpolation: InterpolationType.Step, LimitEnabled: true,
            LimitMinimum: 0.3, LimitMaximum: 0.8));
        engine.Play();

        var snapshot = engine.Tick(TimeSpan.FromMilliseconds(750));

        // Step keeps 0.25, inversion makes 0.75, and range maps it to 0.5.
        Assert.Equal(0.5, snapshot.Values["L0"], precision: 10);
        Assert.Equal(InterpolationType.Step, engine.AxisConfigurations["L0"].Interpolation);
    }

    [Fact]
    public void AxisConfigurationRejectsUnsafeRanges()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AxisConfiguration("L0", Minimum: 0.8, Maximum: 0.2).Normalize());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AxisConfiguration("L0", LimitMinimum: 0.9, LimitMaximum: 0.9).Normalize());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AxisConfiguration("L0", MaximumTravel: 0).Normalize());
    }

    private static ScriptResource Resource(string name, IEnumerable<Keyframe> keyframes)
        => new(name, name + ".funscript", new KeyframeCollection(keyframes), new ChapterCollection(), new BookmarkCollection());

    [Fact]
    public void Live_clock_sampling_ignores_tick_phase_and_does_not_double_position_on_resume()
    {
        var clock = new FakeClock();
        using var engine = new HeadlessPlayerEngine(clock);
        engine.Load(Resource("stroke", [new(0, 0), new(2, 1)]), "L0");
        engine.Seek(TimeSpan.FromMilliseconds(100));
        engine.Play();
        var revision = engine.Current.Revision;
        clock.Advance(TimeSpan.FromMilliseconds(25));
        Assert.Equal(TimeSpan.FromMilliseconds(125), engine.GetClockSample().Position);
        Assert.Equal(TimeSpan.FromMilliseconds(100), engine.Current.Position);
        Assert.Equal(revision, engine.Current.Revision);
        engine.Pause();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromMilliseconds(125), engine.GetClockSample().Position);
        engine.Play();
        clock.Advance(TimeSpan.FromMilliseconds(10));
        Assert.Equal(TimeSpan.FromMilliseconds(135), engine.Tick().Position);
    }

    [Fact]
    public void Natural_internal_wrap_preserves_overshoot_marks_timeline_and_does_not_override_pause()
    {
        var clock = new FakeClock();
        using var engine = new HeadlessPlayerEngine(clock);
        var sink = new RecordingSink();
        using var registered = engine.AddSink(sink);
        engine.Load(Resource("loop", [new(0, 0), new(.8, 1)]), "L0");
        engine.SetLoopAtEnd(true);
        engine.Play();
        var initialRevision = engine.GetClockSample().SeekRevision;
        for (var index = 1; index <= 100; index++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(807));
            var snapshot = engine.Tick();
            Assert.Equal(PlayerState.Playing, snapshot.State);
            var expected = TimeSpan.FromMilliseconds(index * 7);
            Assert.Equal(expected, engine.GetClockSample().Position);
            Assert.InRange(Math.Abs(snapshot.Position.Ticks - expected.Ticks), 0, 1);
            Assert.Equal(initialRevision + index, snapshot.SeekRevision);
            Assert.True(sink.Frames[^1].StartsNewTimeline);
        }
        engine.Pause();
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(PlayerState.Paused, engine.Tick().State);
        Assert.Equal(TimeSpan.FromMilliseconds(700), engine.Position);
        engine.Play();
        engine.SetLoopAtEnd(false);
        clock.Advance(TimeSpan.FromMilliseconds(120));
        Assert.Equal(PlayerState.Completed, engine.Tick().State);
        Assert.Equal(TimeSpan.FromMilliseconds(800), engine.Position);
        engine.SetLoopAtEnd(true);
        Assert.Equal(PlayerState.Completed, engine.Tick().State);
        engine.Stop();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(PlayerState.Stopped, engine.Tick().State);
    }

    [Theory]
    [InlineData(1.1, 1.8)]
    [InlineData(3.7, 3.9)]
    [InlineData(3.7, 4.0)] // A segment ending at media end still wins over whole-clip looping/completion.
    public void Internal_segment_wraps_100_times_and_does_not_publish_outside_the_range(double from, double to)
    {
        var clock = new FakeClock();
        using var engine = new HeadlessPlayerEngine(clock);
        var sink = new RecordingSink();
        using var registration = engine.AddSink(sink);
        engine.Load(Resource("clip", [new(0, 0), new(4, 1)]), "L0");
        engine.SetLoopAtEnd(true);
        Assert.True(engine.TrySetSegmentLoop(from, to));
        var start = TimeSpan.FromSeconds(from);
        var end = TimeSpan.FromSeconds(to);
        Assert.Equal(start, engine.Position);
        engine.Play();
        sink.Frames.Clear();
        var revision = engine.GetClockSample().SeekRevision;
        var wraps = 0;
        var suppressed = 0;
        for (var tick = 0; tick < 10_000 && wraps < 100; tick++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            var before = engine.GetRoutedClockSample();
            var count = sink.Frames.Count;
            var snapshot = engine.Tick();
            Assert.Equal(PlayerState.Playing, snapshot.State);
            if (snapshot.SeekRevision > revision)
            {
                Assert.Equal(revision + 1, snapshot.SeekRevision);
                revision = snapshot.SeekRevision;
                wraps++;
                Assert.True(before.Position >= end);
                Assert.InRange(Math.Abs((snapshot.Position - start).Ticks), 0, 1);
                Assert.Equal(count + 1, sink.Frames.Count);
                Assert.True(sink.Frames[^1].StartsNewTimeline);
            }
            else if (before.Position >= end)
            {
                Assert.False(before.OutputAllowed);
                Assert.Equal(count, sink.Frames.Count);
                suppressed++;
            }
        }
        Assert.Equal(100, wraps);
        Assert.True(suppressed > 0);
        Assert.All(sink.Frames, frame => Assert.True(frame.Position >= start && frame.Position < end));
        engine.Pause();
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(revision, engine.Tick().SeekRevision);
        Assert.NotNull(engine.GetSegmentLoop());
        engine.Seek(TimeSpan.Zero);
        Assert.Null(engine.GetSegmentLoop());
    }

    [Fact]
    public void Segment_invalid_replacement_does_not_clear_and_media_lifecycle_does()
    {
        using var engine = new HeadlessPlayerEngine(new FakeClock());
        var media = Resource("clip", [new(0, 0), new(4, 1)]);
        Assert.False(engine.TrySetSegmentLoop(1, 2));
        engine.Load(media, "L0");
        Assert.True(engine.TrySetSegmentLoop(1, 2));
        Assert.False(engine.TrySetSegmentLoop(2, 4.5));
        Assert.False(engine.TrySetSegmentLoop(1, 1 + 1e-12));
        Assert.Equal((1d, 2d), engine.GetSegmentLoop());
        engine.Stop();
        Assert.Null(engine.GetSegmentLoop());
        Assert.True(engine.TrySetSegmentLoop(1, 2));
        engine.Load(media, "L0");
        Assert.Null(engine.GetSegmentLoop());
    }

    [Fact]
    public void Internal_segment_publication_revalidates_in_flight_samples()
    {
        var clock = new FakeClock();
        using var engine = new HeadlessPlayerEngine(clock);
        engine.Load(Resource("clip", [new(0, 0), new(4, 1)]), "L0");
        engine.Play();
        var old = engine.GetRoutedClockSample();
        Assert.True(engine.TrySetSegmentLoop(.5, .75));
        Assert.False(engine.CanPublishRoutedClockSample(old.Position, old.State, old.SeekRevision, old.SegmentRevision, false));
        var current = engine.GetRoutedClockSample();
        bool AllowsCurrent() => engine.CanPublishRoutedClockSample(current.Position, current.State, current.SeekRevision, current.SegmentRevision, true);
        Assert.True(AllowsCurrent());
        var oldSnapshot = engine.Current;
        clock.Advance(TimeSpan.FromMilliseconds(300));
        Assert.False(AllowsCurrent());
        Assert.False(engine.CanPublishSnapshot(oldSnapshot));
        engine.Pause();
        Assert.False(AllowsCurrent());
        engine.ClearSegmentLoop();
        Assert.False(AllowsCurrent());
    }

    private sealed class FakeClock : IMediaClock
    {
        public TimeSpan Now { get; private set; }

        public void Advance(TimeSpan amount) => Now += amount;
    }

    private sealed class RecordingSink : IOutputSink
    {
        public List<OutputFrame> Frames { get; } = [];

        public void Publish(OutputFrame frame) => Frames.Add(frame);
    }

    private sealed class ThrowingSink : IOutputSink
    {
        public void Publish(OutputFrame frame) => throw new InvalidOperationException("test sink");
    }
}
