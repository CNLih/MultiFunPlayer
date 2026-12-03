using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Output;

namespace MultiFunPlayer.Server;

internal static class DesktopOutputImport
{
    internal static (List<OutputTargetDefinition> Targets, string[] Warnings) Read(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject;
        var deviceRoot = root?["Device"] as JsonObject ?? root;
        var selected = Text(deviceRoot?["SelectedDevice"]);
        var devices = (deviceRoot?["Devices"] as JsonArray)?.OfType<JsonObject>() ?? [];
        var matches = devices.Where(device => selected is not null &&
            string.Equals(Text(device["Name"]), selected, StringComparison.OrdinalIgnoreCase)).ToArray();
        if ((root?["OutputTarget"] as JsonObject)?["Items"] is not JsonArray items || items.Count == 0)
            return ([], []);
        if (matches.Length != 1 || matches[0]["Axes"] is not JsonArray deviceAxes
            || Read<int>(matches[0]["OutputPrecision"]) is not (>= 1 and <= 8))
            return ([], ["Output import requires an unambiguous selected desktop device, axis list and precision."]);
        var precision = Read<int>(matches[0]["OutputPrecision"]);
        DeviceAxis.InitializeDefaults();
        var portableAxes = DeviceAxis.All.ToDictionary(axis => axis.Name, _ => new TCodeAxisSettings(Enabled: false),
            StringComparer.OrdinalIgnoreCase);
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in deviceAxes)
        {
            if (entry is not JsonObject axis || Text(axis["Name"]) is not { } name
                || !seen.Add(name) || Read<bool>(axis["Enabled"]) is not { } isEnabled
                || (isEnabled && !portableAxes.ContainsKey(name)))
                return ([], ["Output import cannot safely represent the selected desktop device axis set."]);
            if (isEnabled)
                enabled.Add(name);
        }

        var targets = new List<OutputTargetDefinition>();
        var warnings = new List<string>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i] as JsonObject;
            var type = Text(item?["$type"])?.Split(',', 2)[0].Trim();
            var protocol = type switch
            {
                "MultiFunPlayer.OutputTarget.ViewModels.TcpOutputTarget" => "tcp",
                "MultiFunPlayer.OutputTarget.ViewModels.UdpOutputTarget" => "udp",
                _ => null
            };
            var endpoint = ParseHostPort(Text(item?["Endpoint"]));
            if (protocol is null || endpoint is null)
            {
                warnings.Add($"Output item {i + 1} skipped: unsupported type or invalid/credential-bearing endpoint.");
                continue;
            }
            if (item!["UpdateType"] is not null && Read<int>(item["UpdateType"]) != 0
                && !string.Equals(Text(item["UpdateType"]), "FixedUpdate", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Output item {i + 1} skipped: only fixed-update targets are imported.");
                continue;
            }
            var context = (item["UpdateContextSettings"] as JsonObject)?["TCodeThreadFixedUpdateContext"] as JsonObject;
            var period = Read<int>(context?["UpdateInterval"]) ?? 10;
            if (HasInvalid<int>(context, "UpdateInterval") || period is < 3 or > 33
                || HasInvalid<bool>(context, "SendDirtyValuesOnly") || HasInvalid<bool>(context, "OffloadElapsedTime")
                || (item["UpdateContextSettings"] is not null && context is null))
            {
                warnings.Add($"Output item {i + 1} skipped: invalid fixed-update context.");
                continue;
            }
            var ranges = new Dictionary<string, TCodeAxisSettings>(portableAxes, StringComparer.OrdinalIgnoreCase);
            if (item["AxisSettings"] is not JsonObject axisSettings ||
                !TryReadAxes(axisSettings, enabled, ranges) || !ranges.Values.Any(axis => axis.Enabled))
            {
                warnings.Add($"Output item {i + 1} skipped: incomplete, invalid or entirely disabled axis calibration.");
                continue;
            }
            var hz = (int)Math.Round(1000d / period);
            if (hz is < PlaybackRates.MinimumHz or > PlaybackRates.MaximumHz)
                throw new InvalidOperationException("Desktop period conversion is outside portable playback rates.");
            if (1000 % period != 0)
                warnings.Add($"Output item {i + 1}: milliseconds converted to nearest integer Hz.");
            if (Read<bool>(context?["UsePreciseSleep"]) == true)
                warnings.Add($"Output item {i + 1}: desktop precise-sleep option does not apply on the portable host.");
            targets.Add(new($"desktop-{protocol}-{i + 1}", $"Desktop {protocol.ToUpperInvariant()} #{i + 1}",
                protocol, endpoint, AutoConnect: false, UpdateRateHz: hz, TCodeAxes: ranges,
                TCodeOutputPrecision: precision, SendDirtyValuesOnly: Read<bool>(context?["SendDirtyValuesOnly"]) ?? true,
                OffloadElapsedTime: Read<bool>(context?["OffloadElapsedTime"]) ?? false, UpdateType: "FixedUpdate"));
        }
        return (targets, warnings.ToArray());
    }

    private static bool TryReadAxes(JsonObject source, HashSet<string> enabled,
        Dictionary<string, TCodeAxisSettings> ranges)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (axis, raw) in source)
        {
            if (!seen.Add(axis) || raw is not JsonObject value)
                return false;
            if (!enabled.Contains(axis))
                continue;
            var min = Read<double>(value["Minimum"]);
            var max = Read<double>(value["Maximum"]);
            var use = Read<bool>(value["Enabled"]);
            if (min is null || max is null || use is null || !double.IsFinite(min.Value) || !double.IsFinite(max.Value)
                || min.Value < 0 || max.Value > 1 || min.Value > max.Value)
                return false;
            ranges[axis] = new(use.Value, min.Value, max.Value);
        }
        return enabled.IsSubsetOf(seen);
    }

    private static string? ParseHostPort(string? text)
    {
        if (text?.Trim() is not { Length: > 0 and <= 2048 } endpoint
            || endpoint.IndexOfAny(['/', '\\', '@', '?', '#', '%']) >= 0 || endpoint.Any(char.IsWhiteSpace))
            return null;
        // The desktop formatter appends the port even to unbracketed IPv6 addresses.
        var separator = endpoint.LastIndexOf(':');
        if (separator > 0 && endpoint[0] != '[' && endpoint.IndexOf(':') != separator
            && IPAddress.TryParse(endpoint[..separator], out var address)
            && address.AddressFamily == AddressFamily.InterNetworkV6)
            endpoint = $"[{address}]{endpoint[separator..]}";
        return Uri.TryCreate($"tcp://{endpoint}", UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
            && uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6
            && uri.Port is >= 1 and <= 65535 ? endpoint : null;
    }

    private static bool HasInvalid<T>(JsonObject? obj, string key) where T : struct
        => obj?[key] is not null && Read<T>(obj[key]) is null;
    private static T? Read<T>(JsonNode? node) where T : struct
        => node is JsonValue value && value.TryGetValue<T>(out var data) ? data : null;
    private static string? Text(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var data) ? data : null;
}
