using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NLog;
using MultiFunPlayer.Common;

namespace MultiFunPlayer.UI.Controls.ViewModels;

/// <summary>An opt-in single-axis tap on the original WPF loop. No files or formatting on the sampler thread.</summary>
internal sealed class DesktopPlaybackTrace : IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Channel<Sample> _queue = Channel.CreateBounded<Sample>(new BoundedChannelOptions(4096)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });
    private readonly Task _writer;
    private long _nextIndex;
    private long _dropped;
    private double _elapsed;
    private bool _ended;
    private KeyframeCollection _firstTrack;

    private DesktopPlaybackTrace(string directory, string caseId, string routeId, DeviceAxis axis)
    {
        Axis = axis;
        _writer = Task.Run(() => WriteAsync(directory, caseId, routeId));
    }

    public DeviceAxis Axis { get; }

    public static DesktopPlaybackTrace TryStart()
    {
        var directory = Environment.GetEnvironmentVariable("MFP_PARITY_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(directory))
            return null;
        try
        {
            var axisName = Environment.GetEnvironmentVariable("MFP_PARITY_CAPTURE_AXIS") ?? "L0";
            var axis = DeviceAxis.Parse(axisName.ToUpperInvariant())
                ?? throw new ArgumentException("Capture axis is not configured for this device.");
            var caseId = Identifier("MFP_PARITY_CASE", "desktop-l0");
            var routeId = Identifier("MFP_PARITY_ROUTE", "internal");
            var destination = Path.GetFullPath(directory);
            if (Directory.Exists(destination) || File.Exists(destination))
                throw new IOException("The capture directory must not already exist.");
            Directory.CreateDirectory(destination);
            return new DesktopPlaybackTrace(destination, caseId, routeId, axis);
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Logger.Error(error, "Could not start the desktop playback parity trace.");
            return null;
        }
    }

    private static string Identifier(string variable, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable) ?? fallback;
        if (value.Length is 0 or > 64 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new ArgumentException($"{variable} must be an ASCII identifier.");
        return value;
    }

    public void Capture(KeyframeCollection track, double mediaPosition, double deltaSeconds, bool playing, double speed,
        double rawScript, double value, bool syncing, bool homing, bool speedLimited)
    {
        if (_ended)
            return;
        if (track is not { Count: > 0 } || (_firstTrack is not null && !ReferenceEquals(track, _firstTrack))
            || !double.IsFinite(mediaPosition) || mediaPosition < 0
            || !double.IsFinite(speed) || speed is < 0.25 or > 4)
        {
            // This initial recorder scopes each capture to one uninterrupted
            // loaded script. A media reset ends the captured timeline.
            _ended = _nextIndex > 0;
            return;
        }
        _firstTrack ??= track;
        if (_nextIndex > 0)
            _elapsed += deltaSeconds;
        var sample = new Sample(_nextIndex++, (long)Math.Round(_elapsed * 1e6), mediaPosition * 1000,
            playing, speed, rawScript, value, syncing, homing, speedLimited);
        if (!_queue.Writer.TryWrite(sample))
            Interlocked.Increment(ref _dropped);
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        try
        {
            if (!_writer.Wait(TimeSpan.FromSeconds(5)))
                Logger.Warn("The desktop parity trace was still draining on exit; do not use a partial capture.");
        }
        catch (AggregateException error)
        {
            Logger.Error(error, "Could not finish the desktop playback parity trace.");
        }
    }

    private async Task WriteAsync(string directory, string caseId, string routeId)
    {
        var framesPath = Path.Combine(directory, "frames.csv");
        var timelinePath = Path.Combine(directory, "timeline.jsonl");
        var samples = 0L;
        using (var frames = NewWriter(framesPath))
        using (var timeline = NewWriter(timelinePath))
        {
            await frames.WriteLineAsync("case_id,sample_index,monotonic_us,media_position_ms,route_id,axis,raw_script_value,final_value,state,sync_active,auto_home_active,speed_limited");
            await foreach (var sample in _queue.Reader.ReadAllAsync())
            {
                await frames.WriteLineAsync(FormattableString.Invariant(
                    $"{caseId},{sample.SampleIndex},{sample.MonotonicUs},{sample.MediaPositionMs:R},{routeId},{Axis.Name},{Number(sample.Raw)},{Number(sample.Final)},{(sample.Playing ? "playing" : "paused")},{Flag(sample.Syncing)},{Flag(sample.Homing)},{Flag(sample.SpeedLimited)}"));
                await timeline.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    sample.SampleIndex, sample.MonotonicUs, sample.MediaPositionMs, sample.Playing, sample.PlaybackSpeed,
                }, JsonOptions));
                samples++;
            }
        }
        var manifest = new
        {
            schemaVersion = 1, kind = "desktop-wpf-live-tap", completed = true, droppedSamples = Interlocked.Read(ref _dropped),
            caseId, routeId, axis = Axis.Name, samples, framesSha256 = Hash(framesPath), timelineSha256 = Hash(timelinePath),
            desktopAssemblySha256 = Hash(typeof(DesktopPlaybackTrace).Assembly.Location),
        };
        // Readers treat the absence of this file as an incomplete capture.
        var pending = Path.Combine(directory, "manifest.partial");
        await File.WriteAllTextAsync(pending, JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonOptions)
        {
            WriteIndented = true
        }) + "\n");
        File.Move(pending, Path.Combine(directory, "manifest.json"));
    }

    private static StreamWriter NewWriter(string path) => new(new FileStream(path, FileMode.CreateNew), new UTF8Encoding(false))
    {
        NewLine = "\n"
    };
    private static string Number(double value) => double.IsFinite(value) ? value.ToString("R", CultureInfo.InvariantCulture) : "";
    private static string Flag(bool value) => value ? "true" : "false";
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private readonly record struct Sample(long SampleIndex, long MonotonicUs, double MediaPositionMs, bool Playing,
        double PlaybackSpeed, double Raw, double Final, bool Syncing, bool Homing, bool SpeedLimited);
}
