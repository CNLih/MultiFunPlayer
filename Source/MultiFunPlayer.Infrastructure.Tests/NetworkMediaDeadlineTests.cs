using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using MultiFunPlayer.Infrastructure.Media;

namespace MultiFunPlayer.Infrastructure.Tests;

public sealed class NetworkMediaDeadlineTests
{
    [Fact]
    public async Task Http_poll_faults_if_the_response_headers_arrive_but_the_body_stalls()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        var polls = 0;
        app.MapGet("/System/Ping", () => Results.Json("Jellyfin"));
        app.MapGet("/Sessions", async context =>
        {
            context.Response.ContentType = "application/json";
            if (Interlocked.Increment(ref polls) == 1)
            {
                await context.Response.WriteAsync("[]", context.RequestAborted);
                return;
            }
            await context.Response.WriteAsync("[", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        });
        await app.StartAsync();
        await using var adapter = new NetworkMediaSourceAdapter(NetworkMediaSourceKind.Jellyfin,
            new Uri(app.Urls.Single()), "test-token", options: new NetworkMediaSourceAdapterOptions
            {
                ConnectTimeout = TimeSpan.FromSeconds(3), PollInterval = TimeSpan.FromMilliseconds(100),
                RequestTimeout = TimeSpan.FromMilliseconds(250)
            });
        var fault = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.Faulted += error => fault.TrySetResult(error);
        Assert.True((await adapter.ConnectAsync()).Connected);
        var exception = await fault.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.IsType<TimeoutException>(exception);
        Assert.Contains("media sample", exception.Message, StringComparison.Ordinal);
        Assert.Equal(NetworkMediaConnectionState.Faulted, adapter.ConnectionState);
    }
}
