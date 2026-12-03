using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

if (args.Length != 1 || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
    throw new ArgumentException("Supply a local trace path and a loopback ASPNETCORE_URLS.");
using var trace = new StreamWriter(new FileStream(args[0], FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
var builder = WebApplication.CreateBuilder(Array.Empty<string>());
var app = builder.Build();
app.UseWebSockets();
app.MapGet("/ready", () => Results.Ok(new { ready = true }));
var lastPeer = 0;
app.Map("/tcode", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest || context.Connection.RemoteIpAddress is not { } ip
        || !System.Net.IPAddress.IsLoopback(ip))
    {
        context.Response.StatusCode = 400;
        return;
    }
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var peer = Interlocked.Increment(ref lastPeer);
    var buffer = new byte[512];
    var used = 0;
    while (socket.State == WebSocketState.Open)
    {
        var received = await socket.ReceiveAsync(buffer.AsMemory(used), context.RequestAborted);
        if (received.MessageType == WebSocketMessageType.Close)
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", context.RequestAborted);
            break;
        }
        used += received.Count;
        if (received.MessageType != WebSocketMessageType.Text || used == buffer.Length && !received.EndOfMessage)
        {
            socket.Abort();
            break;
        }
        if (!received.EndOfMessage)
            continue;
        lock (trace) trace.WriteLine(JsonSerializer.Serialize(new { peer, text = Encoding.UTF8.GetString(buffer, 0, used) }));
        used = 0;
    }
});
await app.RunAsync();
