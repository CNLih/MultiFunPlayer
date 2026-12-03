using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Media;
using MultiFunPlayer.Infrastructure.Storage;
using MultiFunPlayer.Script;

namespace MultiFunPlayer.Server.Tests;

[Collection("Server environment")]
public sealed class MediaFreshnessTests
{
    [Fact]
    public async Task Stale_http_route_suspends_real_tcp_output_and_an_identical_poll_wakes_it()
    {
        DeviceAxis.InitializeDefaults();
        var directory = Directory.CreateTempSubdirectory("mfp-stale-route-");
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var storage = new StorageOptions { ConfigRoot = Path.Combine(directory.FullName, "config"),
                ScriptsRoot = Path.Combine(directory.FullName, "scripts"), LogsRoot = Path.Combine(directory.FullName, "logs") };
            var remote = new PausableHttpPoll();
            using var engine = new HeadlessPlayerEngine();
            await using var sources = new MediaSourceRegistry(storage, NullLogger<MediaSourceRegistry>.Instance,
                networkFactory: remote, secretProvider: _ => "test-token");
            await using var outputs = new OutputTargetRegistry(storage, engine, NullLogger<OutputTargetRegistry>.Instance);
            var catalog = new ScriptCatalog(storage.ScriptsRoot);
            await using var routes = new RuntimeRoutingRegistry(storage, sources, outputs, catalog,
                new RuntimeScriptMatcher(catalog), NullLogger<RuntimeRoutingRegistry>.Instance);
            const string script = """{"actions":[{"at":0,"pos":10},{"at":10000,"pos":90}]}""";
            Assert.True(catalog.TryWrite("test.funscript", script, overwrite: false, out _, out _, out _));
            engine.Load(FunscriptReader.Default.FromText("global.funscript", "test", script).Resource, "L0");
            Assert.Equal(MediaSourceOperationStatus.Success, (await sources.CreateAsync(new("remote", "Remote",
                "jellyfin", "http://mock.invalid", DeviceId: "dev"))).Status);
            Assert.Equal(MediaSourceOperationStatus.Success, (await sources.CreateAsync(new("internal", "Internal", "internal", ""))).Status);
            Assert.Equal(OutputTargetOperationStatus.Success, (await outputs.CreateAsync(new("wire", "Wire", "tcp",
                listener.LocalEndpoint.ToString()!))).Status);
            Assert.Equal(OutputTargetOperationStatus.Success, (await outputs.CreateAsync(new("file", "Independent", "file", "independent.tcode"))).Status);
            Assert.Equal(RuntimeRoutingOperationStatus.Success, (await routes.SetAsync([
                new("remote", ["wire"], ScriptId: "test.funscript", ScriptMatchMode: "manual"),
                new("internal", ["file"])
            ])).Status);
            using var ticker = new RuntimeRouteTicker(routes, sources, outputs, engine,
                new RuntimeScriptEvaluator(catalog, NullLogger<RuntimeScriptEvaluator>.Instance),
                new ConfigurationBuilder().Build(), NullLogger<RuntimeRouteTicker>.Instance);
            using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var client = await listener.AcceptTcpClientAsync(lifetime.Token);
            using var reader = new StreamReader(client.GetStream());
            var received = 0;
            var reading = CountCommands();
            async Task CountCommands()
            {
                while (await reader.ReadLineAsync(lifetime.Token) is { } line)
                    if (line.StartsWith("L0", StringComparison.Ordinal)) Interlocked.Increment(ref received);
            }
            async Task WaitFor(Func<bool> check)
            {
                while (!check()) await Task.Delay(10, lifetime.Token);
            }
            MediaSourceResponse RemoteStatus() => sources.List().Single(source => source.Id == "remote");

            await ticker.StartAsync(CancellationToken.None);
            try
            {
                await WaitFor(() => Volatile.Read(ref received) >= 5);
                remote.Hold();
                await remote.Blocked.Task.WaitAsync(lifetime.Token);
                // A successful outbound control must not refresh the inbound clock sample.
                var poll = sources.GetClock("remote")!.LastSuccessfulPollTimestamp;
                Assert.Equal(MediaSourceOperationStatus.Success, (await sources.PlayAsync("remote")).Status);
                Assert.Equal(poll, sources.GetClock("remote")!.LastSuccessfulPollTimestamp);
                await WaitFor(() => RemoteStatus().ClockStale);
                Assert.True(RemoteStatus().Connected); // transport deadline is longer than the stale threshold
                await Task.Delay(160, lifetime.Token); // let the application stop and the loopback pipe drain
                var count = Volatile.Read(ref received);
                var independent = outputs.List().Single(target => target.Id == "file").SentFrames;
                engine.Seek(TimeSpan.FromSeconds(0.25));
                await WaitFor(() => outputs.List().Single(target => target.Id == "file").SentFrames > independent);
                await Task.Delay(160, lifetime.Token);
                Assert.Equal(count, Volatile.Read(ref received));

                remote.Resume.TrySetResult(); // unchanged source state, but now fresh again
                await WaitFor(() => !RemoteStatus().ClockStale && Volatile.Read(ref received) > count);

                remote.ClearSession();
                await WaitFor(() => sources.GetClock("remote") is { Connected: true, HasActiveMedia: false });
                Assert.False(RemoteStatus().ClockStale);
                await Task.Delay(120, lifetime.Token);
                var idleCount = Volatile.Read(ref received);
                await Task.Delay(150, lifetime.Token);
                Assert.Equal(idleCount, Volatile.Read(ref received));
                remote.RestoreSession();
                await WaitFor(() => Volatile.Read(ref received) > idleCount);
            }
            finally
            {
                remote.Resume.TrySetResult();
                await ticker.StopAsync(CancellationToken.None);
                await lifetime.CancelAsync();
                try { await reading; }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class PausableHttpPoll : INetworkMediaSourceAdapterFactory
    {
        private int _hold;
        private int _empty;
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Hold() => Volatile.Write(ref _hold, 1);
        public void ClearSession() => Volatile.Write(ref _empty, 1);
        public void RestoreSession() => Volatile.Write(ref _empty, 0);

        public NetworkMediaSourceAdapter Create(NetworkMediaSourceKind kind, Uri endpoint, string? token,
            string? deviceId = null, HttpMessageHandler? handler = null)
            => new(kind, endpoint, token, deviceId, new Handler(this), new NetworkMediaSourceAdapterOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(100), RequestTimeout = TimeSpan.FromSeconds(5)
            });

        private sealed class Handler(PausableHttpPoll owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var sessions = request.RequestUri!.AbsolutePath == "/Sessions";
                if (sessions && Volatile.Read(ref owner._hold) != 0)
                {
                    owner.Blocked.TrySetResult();
                    await owner.Resume.Task.WaitAsync(cancellationToken);
                }
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(sessions
                        ? Volatile.Read(ref owner._empty) != 0 ? "[]" : """[{"Id":"s","DeviceId":"dev","PlayState":{"PositionTicks":5000000,"IsPaused":false},"NowPlayingItem":{"Id":"item","Path":"/test.mp4","RunTimeTicks":100000000}}]"""
                        : "{}", Encoding.UTF8, "application/json")
                };
            }
        }
    }
}
