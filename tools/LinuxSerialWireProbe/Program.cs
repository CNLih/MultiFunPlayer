using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using MultiFunPlayer.Infrastructure.Transport;

// No real device paths come from arguments or host enumeration. The two
// endpoints are created afresh under Linux devpts and destroyed by this process.
using var first = Terminal.Create();
using var second = Terminal.Create();
if (first.SlavePath == second.SlavePath)
    throw new InvalidOperationException("test requires distinct PTY peers");
await using var outgoing = new SerialOutputTransport("pty-old", first.SlavePath, new SerialPortSettings { BaudRate = 115200 });
await outgoing.ConnectAsync();
var before = await Exchange(first.Master, outgoing, "L03400I10\n", 32);
first.Master.Dispose();
var detected = false;
try { await outgoing.SendAsync(Encoding.ASCII.GetBytes("L00000I10\n")).AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
catch (OutputTransportException) { detected = true; }
if (!detected) throw new IOException("A disconnected fake peer falsely acknowledged a write");
await outgoing.DisconnectAsync();
if (outgoing.IsConnected) throw new IOException("Old serial transport did not disconnect");
await using var replacement = new SerialOutputTransport("pty-new", second.SlavePath, new SerialPortSettings { BaudRate = 115200 });
await replacement.ConnectAsync();
var after = await Exchange(second.Master, replacement, "L06899I10\n", 32);
await replacement.DisconnectAsync();
Console.WriteLine(JsonSerializer.Serialize(new { distinctPtys = true, faultDetected = detected, before, after,
    disconnected = !replacement.IsConnected, baudSetting = replacement.Settings.BaudRate }));

static async Task<string> Exchange(FileStream master, SerialOutputTransport sender, string command, int count)
{
    var expected = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(command, count)));
    var received = new byte[expected.Length];
    var read = master.ReadExactlyAsync(received).AsTask();
    for (var index = 0; index < count; index++)
        await sender.SendAsync(Encoding.ASCII.GetBytes(command));
    await read.WaitAsync(TimeSpan.FromSeconds(4));
    if (!received.AsSpan().SequenceEqual(expected))
        throw new IOException("Unexpected bytes or serial framing");
    return Encoding.ASCII.GetString(received);
}

internal sealed class Terminal(FileStream master, string slavePath) : IDisposable
{
    public FileStream Master { get; } = master;
    public string SlavePath { get; } = slavePath;
    public static Terminal Create()
    {
        int fd = Open(2 | 0x100);
        if (fd < 0) throw new IOException("posix_openpt failed");
        var handle = new SafeFileHandle((nint)fd, ownsHandle: true);
        try
        {
            if (Grant(fd) != 0 || Unlock(fd) != 0) throw new IOException("unable to set up isolated PTY");
            var path = Marshal.PtrToStringAnsi(Name(fd));
            if (path is null || !path.StartsWith("/dev/pts/", StringComparison.Ordinal))
                throw new IOException("not a PTY device");
            return new(new FileStream(handle, FileAccess.ReadWrite, 4096, isAsync: false), path);
        }
        catch { handle.Dispose(); throw; }
    }
    public void Dispose() => Master.Dispose();
    [DllImport("libc", EntryPoint = "posix_openpt")] private static extern int Open(int flags);
    [DllImport("libc", EntryPoint = "grantpt")] private static extern int Grant(int fd);
    [DllImport("libc", EntryPoint = "unlockpt")] private static extern int Unlock(int fd);
    [DllImport("libc", EntryPoint = "ptsname")] private static extern IntPtr Name(int fd);
}
