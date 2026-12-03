using System.Diagnostics;
using MultiFunPlayer.Infrastructure.Media;

namespace MultiFunPlayer.Server.Tests;

public sealed class ExternalSegmentPlaybackTests
{
    private const long Root = 123456;
    private static long At(double seconds) => Root + (long)(Stopwatch.Frequency * seconds);
    private static readonly NetworkMediaState Media = new("s", "d", "m", "/m.mp4", true,
        TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(.4), 1);

    [Fact]
    public void Only_an_in_range_poll_started_after_command_acceptance_reopens_output()
    {
        var loop = new ExternalSegmentPlayback(.4, 1.25, Sample(0, .4, At(0), At(0)));
        Assert.False(loop.Step(Sample(0, .4, At(.1), At(.2)), TimeSpan.FromSeconds(.4), At(.2)).Publish);
        loop.CompleteDispatch(new(At(.25), 1));
        Assert.False(loop.Step(Sample(1, .4, At(.20), At(.3)), TimeSpan.FromSeconds(.4), At(.3)).Publish);
        Assert.False(loop.Step(Sample(1, 1.7, At(.30), At(.4)), TimeSpan.FromSeconds(1.7), At(.4)).Publish);
        Assert.False(loop.Step(Sample(1, .95, At(.40), At(.45)), TimeSpan.FromSeconds(.95), At(.45)).Publish);
        Assert.Equal(ExternalSegmentPhase.AwaitingObservation, loop.Phase);
        Assert.True(loop.Step(Sample(1, .49, At(.51), At(.52)), TimeSpan.FromSeconds(.50), At(.52)).Publish);
        var boundary = loop.Step(Sample(1, 1.3, At(1.25), At(1.26)), TimeSpan.FromSeconds(1.3), At(1.26));
        Assert.False(boundary.Publish);
        Assert.Equal(TimeSpan.FromSeconds(.4), boundary.Seek);
        Assert.Null(loop.Step(Sample(1, 1.4, At(1.4), At(1.4)), TimeSpan.FromSeconds(1.4), At(1.4)).Seek);
    }

    [Fact]
    public void Failure_timeout_competing_revision_and_new_media_never_reopen_an_old_segment()
    {
        ExternalSegmentPlayback Fresh() => new(.4, 1.25, Sample(0, .4, At(0), At(0)));
        var loop = Fresh();
        loop.CompleteDispatch(null);
        Assert.False(loop.Step(Sample(0, .4, At(.5), At(.51)), TimeSpan.FromSeconds(.4), At(.51)).Publish);
        Assert.Equal(ExternalSegmentPhase.Faulted, loop.Phase);
        loop = Fresh();
        loop.CompleteDispatch(new(At(.1), 1));
        Assert.False(loop.Step(Sample(1, .5, At(3.15), At(3.2)), TimeSpan.FromSeconds(.5), At(3.2)).Publish);
        Assert.Equal(ExternalSegmentPhase.Faulted, loop.Phase);
        loop = Fresh();
        loop.CompleteDispatch(new(At(.1), 1));
        Assert.False(loop.Step(Sample(2, .5, At(.15), At(.2)), TimeSpan.FromSeconds(.5), At(.2)).Publish);
        Assert.Equal(ExternalSegmentPhase.Faulted, loop.Phase);
        loop = Fresh();
        loop.CompleteDispatch(new(At(.1), 1));
        var other = Sample(1, .5, At(.15), At(.2)) with { ConnectionEpoch = 43 };
        Assert.False(loop.Step(other, TimeSpan.FromSeconds(.5), At(.2)).Publish);
        Assert.Equal(ExternalSegmentPhase.Retired, loop.Phase);
    }

    [Fact]
    public void Paused_stale_and_boundary_clocks_do_not_leak_frames_or_dispatch_wraps()
    {
        var loop = new ExternalSegmentPlayback(.4, 1.25, Sample(0, .4, At(0), At(0)));
        loop.CompleteDispatch(new(At(.1), 1));
        var sample = Sample(1, .51, At(.4), At(.42));
        Assert.True(loop.Step(sample, TimeSpan.FromSeconds(.51), At(.42)).Publish);
        Assert.Equal(default(ExternalSegmentDecision), loop.Step(sample, TimeSpan.FromSeconds(.7), At(2.1)));
        var paused = Sample(1, 1.3, At(2.2), At(2.21), playing: false);
        Assert.Equal(default(ExternalSegmentDecision), loop.Step(paused, TimeSpan.FromSeconds(1.3), At(2.23)));
        Assert.Equal(ExternalSegmentPhase.Running, loop.Phase);
    }

    [Theory]
    [InlineData(2.249, false)]
    [InlineData(2.25, true)]
    [InlineData(.001, false)]
    [InlineData(0, true)]
    public void Confirmed_explicit_seek_obeys_exact_desktop_margin(double target, bool clears)
    {
        var loop = new ExternalSegmentPlayback(1.0, 1.25, Sample(0, 1, At(0), At(0)));
        loop.CompleteDispatch(new(At(.1), 1));
        Assert.True(loop.Step(Sample(1, 1.02, At(.35), At(.36)), TimeSpan.FromSeconds(1.02), At(.36)).Publish);
        var intent = new ExplicitMediaSeek(2, At(.45), TimeSpan.FromSeconds(target));
        var oldPoll = Sample(2, target, At(.43), At(.56), playing: false) with { LastExplicitSeek = intent };
        Assert.Equal(default(ExternalSegmentDecision), loop.Step(oldPoll, TimeSpan.FromSeconds(target), At(.56)));
        Assert.Equal(ExternalSegmentPhase.AwaitingObservation, loop.Phase);
        var wrong = Sample(2, 1.15, At(.58), At(.6), playing: false) with { LastExplicitSeek = intent };
        Assert.Equal(default(ExternalSegmentDecision), loop.Step(wrong, TimeSpan.FromSeconds(1.15), At(.6)));
        if (clears)
        {
            var insideTolerance = target == 0 ? .001 : target - .001;
            var almost = Sample(2, insideTolerance, At(.605), At(.61), playing: false) with { LastExplicitSeek = intent };
            Assert.Equal(default(ExternalSegmentDecision), loop.Step(almost, TimeSpan.FromSeconds(insideTolerance), At(.61)));
        }
        var fresh = Sample(2, target, At(.62), At(.64), playing: false) with { LastExplicitSeek = intent };
        var decision = loop.Step(fresh, TimeSpan.FromSeconds(target), At(.64));
        Assert.Equal(clears, decision.Release);
        Assert.False(decision.Publish);
        Assert.Equal(clears ? ExternalSegmentPhase.Released : ExternalSegmentPhase.Running, loop.Phase);
    }

    [Fact]
    public void A_new_known_manual_seek_can_replace_an_unconfirmed_wrap_but_needs_its_own_poll()
    {
        var loop = new ExternalSegmentPlayback(.4, 1.25, Sample(0, .4, At(0), At(0)));
        loop.CompleteDispatch(new(At(.1), 1));
        var newSeek = new ExplicitMediaSeek(2, At(.22), TimeSpan.FromSeconds(.9));
        var s = Sample(2, .4, At(.3), At(.31), playing: false) with { LastExplicitSeek = newSeek };
        Assert.False(loop.Step(s, TimeSpan.FromSeconds(.4), At(.31)).Publish);
        var p = Sample(2, .9, At(.37), At(.38), playing: false) with { LastExplicitSeek = newSeek };
        Assert.True(loop.Step(p, TimeSpan.FromSeconds(.9), At(.38)).Publish);
    }

    private static MediaClockSample Sample(long revision, double position, long started, long finished, bool playing = true)
    {
        var state = Media with { Position = TimeSpan.FromSeconds(position), Playing = playing };
        return new(true, new("s", "d", "m", "/m.mp4", playing, 4, position, 1, null), DateTimeOffset.UnixEpoch,
            finished, revision, finished, TimeSpan.FromSeconds(1.5), true, new(state, started), 42, true);
    }
}
