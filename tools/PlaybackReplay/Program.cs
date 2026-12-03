using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Script;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: PlaybackReplay <request.json> <new-output-directory>");
    return 2;
}

try
{
    Replay(args[0], args[1]);
    return 0;
}
catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException
    or UnauthorizedAccessException or JsonException or OverflowException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void Replay(string requestPath, string outputPath)
{
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<InterpolationType>(allowIntegerValues: false) }
    };
    var requestFile = Path.GetFullPath(requestPath);
    var request = JsonSerializer.Deserialize<ReplayRequest>(File.ReadAllText(requestFile), options)
        ?? throw new InvalidDataException("Missing replay request.");
    if (request.SchemaVersion != 1 || !ValidId(request.CaseId) || !ValidId(request.RouteId))
        throw new InvalidDataException("Schema version must be 1 and caseId/routeId must be ASCII identifiers.");
    var parent = Path.GetDirectoryName(requestFile)!;
    var scriptFile = Path.GetFullPath(request.Script, parent);
    var timelineFile = Path.GetFullPath(request.Timeline, parent);
    var reference = request.ReferenceManifest is null ? null : Path.GetFullPath(request.ReferenceManifest, parent);
    var referenceSamples = reference is null ? null : CheckReference(reference, request, timelineFile);

    DeviceAxis.InitializeDefaults();
    if (request.Axes is not { Length: > 0 } || request.Axes.Any(axis => axis is null || !ValidAxis(axis.Axis)))
        throw new InvalidDataException("Supply explicit configurations for all compared axes.");
    var configs = request.Axes.ToDictionary(axis => axis.Axis, axis => axis.Normalize(), StringComparer.OrdinalIgnoreCase);
    var parsed = FunscriptReader.Default.FromPath(scriptFile);
    if (!parsed.IsSuccess || !ValidAxis(request.SingleAxis))
        throw new InvalidDataException("The Funscript could not be parsed or singleAxis is invalid.");
    var tracks = parsed.IsMultiAxis
        ? parsed.Resources.ToDictionary(pair => pair.Key.Name, pair => pair.Value.Keyframes, StringComparer.OrdinalIgnoreCase)
        : new Dictionary<string, KeyframeCollection>(StringComparer.OrdinalIgnoreCase) { [request.SingleAxis] = parsed.Resource.Keyframes };
    if (tracks.Keys.Any(axis => !configs.ContainsKey(axis)))
        throw new InvalidDataException("A script axis has no explicit replay configuration.");
    if (request.CompareAxes is { } comparisonAxes && (comparisonAxes.Length == 0
        || comparisonAxes.Distinct(StringComparer.OrdinalIgnoreCase).Count() != comparisonAxes.Length
        || comparisonAxes.Any(axis => !ValidAxis(axis) || !configs.ContainsKey(axis))))
        throw new InvalidDataException("compareAxes must list distinct configured axes.");
    var selectedAxes = request.CompareAxes?.ToHashSet(StringComparer.OrdinalIgnoreCase);
    var session = new RoutePlaybackSession { Sync = (request.Sync
        ?? throw new InvalidDataException("Supply explicit sync options.")).Normalize() };
    var output = Path.GetFullPath(outputPath);
    if (Directory.Exists(output) || File.Exists(output))
        throw new IOException("The output directory must not already exist.");
    var temporary = output + ".tmp-" + Guid.NewGuid().ToString("N");
    Directory.CreateDirectory(temporary);
    try
    {
        long sampleCount = 0, rowCount = 0, previousTime = -1, seekRevision = 0;
        using (var writer = new StreamWriter(Path.Combine(temporary, "frames.csv"), append: false, new UTF8Encoding(false)))
        {
            writer.NewLine = "\n";
            writer.WriteLine("case_id,sample_index,monotonic_us,media_position_ms,route_id,axis,raw_script_value,final_value,state,sync_active,auto_home_active,speed_limited");
            foreach (var line in File.ReadLines(timelineFile))
            {
                var sample = JsonSerializer.Deserialize<TimelineSample>(line, options)
                    ?? throw new InvalidDataException($"Missing timeline sample {sampleCount}.");
                if (sample.SampleIndex != sampleCount || sample.MonotonicUs < 0 || sample.MonotonicUs < previousTime
                    || !double.IsFinite(sample.MediaPositionMs) || sample.MediaPositionMs < 0
                    || !double.IsFinite(sample.PlaybackSpeed) || sample.PlaybackSpeed is < 0.25 or > 4)
                    throw new InvalidDataException($"Invalid, dropped or out-of-order timeline sample {sampleCount}.");
                // Older reference captures do not carry explicit seek events.
                // When present, keep the last observed revision until a newer one arrives.
                if (sample.SeekRevision is { } revision)
                {
                    if (revision < seekRevision)
                        throw new InvalidDataException($"Seek revision regressed at timeline sample {sampleCount}.");
                    seekRevision = revision;
                }
                var frame = session.Step("fixture", TimeSpan.FromMilliseconds(sample.MediaPositionMs),
                    TimeSpan.FromTicks(checked(sample.MonotonicUs * 10)), sample.Playing, sample.PlaybackSpeed,
                    tracks, configs, out var diagnostics, seekRevision);
                foreach (var (axis, tick) in diagnostics)
                {
                    if (selectedAxes is not null && !selectedAxes.Contains(axis))
                        continue;
                    writer.WriteLine(FormattableString.Invariant(
                        $"{request.CaseId},{sampleCount},{sample.MonotonicUs},{sample.MediaPositionMs:R},{request.RouteId},{axis.ToUpperInvariant()},{Number(tick.RawScriptValue)},{Number(frame.Values.TryGetValue(axis, out var value) ? value : null)},{(sample.Playing ? "playing" : "paused")},{Flag(tick.SyncActive)},{Flag(tick.AutoHomeActive)},{Flag(tick.SpeedLimited)}"));
                    rowCount++;
                }
                previousTime = sample.MonotonicUs;
                sampleCount++;
            }
        }
        if (rowCount == 0 || (referenceSamples is { } expected && sampleCount != expected))
            throw new InvalidDataException("The timeline is empty or its sample count did not match the reference manifest.");
        var manifest = new
        {
            schemaVersion = 1, kind = "portable-candidate", samples = sampleCount, rows = rowCount,
            requestSha256 = Hash(requestFile), scriptSha256 = Hash(scriptFile), timelineSha256 = Hash(timelineFile),
            referenceManifestSha256 = reference is null ? null : Hash(reference),
            applicationAssemblySha256 = Hash(typeof(RoutePlaybackSession).Assembly.Location),
            coreAssemblySha256 = Hash(typeof(DeviceAxis).Assembly.Location),
            framesSha256 = Hash(Path.Combine(temporary, "frames.csv")),
        };
        File.WriteAllText(Path.Combine(temporary, "manifest.json"), JsonSerializer.Serialize(manifest, options) + "\n");
        Directory.Move(temporary, output);
        Console.WriteLine($"Wrote {rowCount} candidate frame rows from {sampleCount} timeline samples.");
    }
    finally
    {
        if (Directory.Exists(temporary))
            Directory.Delete(temporary, recursive: true);
    }
}

static long? CheckReference(string path, ReplayRequest request, string timeline)
{
    using var manifest = JsonDocument.Parse(File.ReadAllText(path));
    var root = manifest.RootElement;
    if (root.ValueKind != JsonValueKind.Object || !IsString("kind", "desktop-wpf-live-tap")
        || !root.TryGetProperty("completed", out var complete) || complete.ValueKind != JsonValueKind.True
        || ReadInteger("droppedSamples") != 0 || ReadInteger("samples") is not > 0)
        throw new InvalidDataException("The Windows trace is incomplete or dropped samples.");
    if (!IsString("caseId", request.CaseId) || !IsString("routeId", request.RouteId)
        || request.CompareAxes is not { Length: 1 } || !IsString("axis", request.CompareAxes[0])
        || !IsString("timelineSha256", Hash(timeline))
        || !IsString("framesSha256", Hash(Path.Combine(Path.GetDirectoryName(path)!, "frames.csv"))))
        throw new InvalidDataException("The reference identity, compared axis, or file hashes did not match.");
    return ReadInteger("samples");

    bool IsString(string name, string expected) => root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String && value.GetString() == expected;
    long? ReadInteger(string name) => root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}

static bool ValidId(string value) => !string.IsNullOrEmpty(value) && value.Length <= 64
    && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
static bool ValidAxis(string? value) => value is { Length: 2 } && char.IsAsciiLetterUpper(value[0]) && char.IsAsciiDigit(value[1]);
static string Number(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "";
static string Flag(bool value) => value ? "true" : "false";
static string Hash(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexStringLower(SHA256.HashData(stream));
}

sealed record ReplayRequest(int SchemaVersion, string CaseId, string RouteId, string Script, string Timeline,
    AxisConfiguration[] Axes, PlaybackSyncOptions Sync)
{
    public string SingleAxis { get; init; } = "L0";
    public string[]? CompareAxes { get; init; }
    public string? ReferenceManifest { get; init; }
}

sealed class TimelineSample
{
    public required long SampleIndex { get; init; }
    public required long MonotonicUs { get; init; }
    public required double MediaPositionMs { get; init; }
    public required bool Playing { get; init; }
    public required double PlaybackSpeed { get; init; }
    public long? SeekRevision { get; init; }
}
