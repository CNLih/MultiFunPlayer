using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MultiFunPlayer.Infrastructure.Media;
using MultiFunPlayer.Infrastructure.Storage;

namespace MultiFunPlayer.Server.Tests;

public sealed class ObservedSeekIntegrationTests
{
    [Fact]
    public async Task A_poll_started_before_accepted_seek_is_timestamped_earlier_even_if_its_body_arrives_later()
    {
        var root = Directory.CreateTempSubdirectory("mfp-observed-seek-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var fixture = new ControlledPoll();
            await using var registry = new MediaSourceRegistry(new StorageOptions { ConfigRoot = root.FullName },
                NullLogger<MediaSourceRegistry>.Instance, networkFactory: fixture, secretProvider: _ => "fixture");
            var created = await registry.CreateAsync(new("remote", "Remote", "jellyfin", "http://fixture.invalid", DeviceId: "dev"), timeout.Token);
            Assert.Equal(MediaSourceOperationStatus.Success, created.Status);
            fixture.HoldNextPoll();
            await fixture.OldPollEntered.Task.WaitAsync(timeout.Token);
            var before = registry.GetClock("remote")!;
            var command = registry.SendObservedSeekAsync("remote", TimeSpan.FromSeconds(.35), before, false, timeout.Token);
            await fixture.SeekEntered.Task.WaitAsync(timeout.Token);
            // The media registry must not be held by the remote request, and
            // unrelated HTTP polling/sources must remain available meanwhile.
            var during = await Task.Run(() => registry.GetClock("remote"), timeout.Token).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(2d, during!.State.PositionSeconds);
            fixture.ReleaseSeek.TrySetResult();
            var accepted = await command.WaitAsync(timeout.Token);
            Assert.NotNull(accepted);
            Assert.Equal(before.SeekRevision + 1, accepted.SeekRevision);
            var after = registry.GetClock("remote")!;
            Assert.Equal(2d, after.State.PositionSeconds);
            Assert.Equal(before.Observation, after.Observation);
            Assert.Equal(before.LastSuccessfulPollTimestamp, after.LastSuccessfulPollTimestamp);
            Assert.Equal("/Sessions/session/Playing/Seek?SeekPositionTicks=3500000", fixture.SeekPath);
            fixture.ReleaseOldPoll.TrySetResult();
            await fixture.NewPollEntered.Task.WaitAsync(timeout.Token);
            var old = registry.GetClock("remote")!;
            Assert.True(old.LastSuccessfulPollTimestamp > accepted.AcceptedTimestamp);
            Assert.True(old.Observation!.StartedTimestamp < accepted.AcceptedTimestamp);
            Assert.Equal(2d, old.Observation.State.Position.TotalSeconds);
            fixture.ReleaseNewPoll.TrySetResult();
            while (registry.GetClock("remote")!.Observation!.State.Position.TotalSeconds != .35)
                await Task.Delay(15, timeout.Token);
            var observed = registry.GetClock("remote")!;
            Assert.True(observed.Observation!.StartedTimestamp > accepted.AcceptedTimestamp);
            Assert.Equal(accepted.SeekRevision, observed.SeekRevision);
            Assert.Null(observed.LastExplicitSeek); // Automatic wrap never impersonates an operator command.
            Assert.Equal(MediaSourceOperationStatus.Success, (await registry.SeekAsync("remote", TimeSpan.FromSeconds(.9), timeout.Token)).Status);
            var manual = registry.GetClock("remote")!;
            Assert.Equal(.9, manual.LastExplicitSeek!.Target.TotalSeconds);
            Assert.Equal(manual.SeekRevision, manual.LastExplicitSeek.Revision);
            Assert.True(manual.LastExplicitSeek.AcceptedTimestamp > accepted.AcceptedTimestamp);
            Assert.Equal(.35, manual.Observation!.State.Position.TotalSeconds);

        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class ControlledPoll : INetworkMediaSourceAdapterFactory
    {
        internal TaskCompletionSource OldPollEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseOldPoll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource NewPollEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseNewPoll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SeekEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseSeek { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? SeekPath { get; set; }
        private int _armed;
        internal void HoldNextPoll() => Interlocked.CompareExchange(ref _armed, 1, 0);

        public NetworkMediaSourceAdapter Create(NetworkMediaSourceKind kind, Uri endpoint, string? token,
            string? deviceId = null, HttpMessageHandler? handler = null) => new(kind, endpoint, token, deviceId,
                new Handler(this), new NetworkMediaSourceAdapterOptions { PollInterval = TimeSpan.FromMilliseconds(180) });

        private sealed class Handler(ControlledPoll owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/Seek", StringComparison.Ordinal))
                {
                    owner.SeekPath = request.RequestUri.PathAndQuery;
                    owner.SeekEntered.TrySetResult();
                    await owner.ReleaseSeek.Task.WaitAsync(cancellationToken);
                    return Reply("{}");
                }
                if (path != "/Sessions") return Reply("{}");
                long ticks = 20_000_000;
                if (Interlocked.CompareExchange(ref owner._armed, 2, 1) == 1)
                {
                    owner.OldPollEntered.TrySetResult();
                    await owner.ReleaseOldPoll.Task.WaitAsync(cancellationToken);
                }
                else if (Volatile.Read(ref owner._armed) == 2)
                {
                    owner.NewPollEntered.TrySetResult();
                    await owner.ReleaseNewPoll.Task.WaitAsync(cancellationToken);
                    ticks = 3_500_000;
                }
                return Reply($$$"""[{"Id":"session","DeviceId":"dev","PlayState":{"PositionTicks":{{{ticks}}},"IsPaused":false},"NowPlayingItem":{"Id":"item","Path":"/m.mp4","RunTimeTicks":40000000}}]""");
            }

            private static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
