using System.Net;
using System.Net.Sockets;
using System.Text;
using MultiFunPlayer.Application;
using MultiFunPlayer.Infrastructure.Output;
using MultiFunPlayer.Infrastructure.Transport;

namespace MultiFunPlayer.Server.Tests;

public sealed class PolledTcpPipelineTests
{
    [Fact]
    public async Task Polled_route_events_reach_tcp_with_target_range_and_segment_duration()
    {
        MultiFunPlayer.Common.DeviceAxis.InitializeDefaults();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var transport = new TcpOutputTransport("polled-tcp", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        await transport.ConnectAsync(timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        using var received = new StreamReader(peer.GetStream(), Encoding.ASCII);
        await using var sink = new PolledTCodeOutputSink(transport,
            new TCodeAxisPolicy(new Dictionary<string, TCodeAxisSettings> { ["L0"] = new(Minimum: .2, Maximum: .8) }),
            outputPrecision: 4);
        var route = new RoutePlaybackSession { CapturePolledAxisEvents = true, Sync = new(DurationSeconds: 0) };
        var tracks = new Dictionary<string, MultiFunPlayer.Common.KeyframeCollection> {
            ["L0"] = [new(1, .2), new(1.5, .9), new(1.75, .1)]
        };
        var axes = new Dictionary<string, AxisConfiguration> { ["L0"] = new("L0") };
        OutputFrame At(double seconds, int ms, long seek = 0) => route.Step("file", TimeSpan.FromSeconds(seconds),
            TimeSpan.FromMilliseconds(ms), true, 1, tracks, axes, seek);
        sink.Publish(At(.99, 0)); // first target has no segment duration; not sent
        sink.Publish(At(1.01, 20));
        Assert.Equal("L07399I500", await received.ReadLineAsync(timeout.Token));
        sink.Publish(At(1.03, 40));
        sink.Publish(At(1.51, 50, 1));
        Assert.Equal("L02600I250", await received.ReadLineAsync(timeout.Token));
    }

}
