extern alias frozenCore;

using System.Globalization;
using System.Text.Json;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Output;

// Known axes only, under the original default axis order. The WPF settings
// shim carries inputs only; DeviceAxis.cs is compiled verbatim from Git.
var precision = int.Parse(args[0], CultureInfo.InvariantCulture);
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
DeviceAxis.InitializeFromDevice(new() { OutputPrecision = precision, Axes =
    [new() { Name = "L0" }, new() { Name = "L1" }, new() { Name = "R0" }] });
frozenCore::MultiFunPlayer.Common.DeviceAxis.InitializeDefaults();
var profile = new Dictionary<string, TCodeAxisSettings> { ["L0"] = new(true, .2, .8), ["R0"] = new(false) };
var policy = new TCodeAxisPolicy(profile);
var points = new[] { 0d, 1d, .5, .1, .9, .0005, .9995, .23456789, 1d / 3, .499999999, .500000001 };
var elapsedPoints = new[] { 10d, 7.249, 7.25, 7.251, 10.499, 19.75 };
foreach (var profileEnabled in new[] { false, true })
foreach (var offload in new[] { false, true })
foreach (var elapsed in elapsedPoints)
for (var i = 0; i < points.Length; i++)
{
    var values = new Dictionary<string, double> { ["L0"] = points[i], ["L1"] = points[(i + 3) % points.Length],
        ["R0"] = points[(i + 6) % points.Length] };
    var legacyValues = DeviceAxis.All.Where(axis => !profileEnabled || !profile.TryGetValue(axis.Name, out var setting) || setting.Enabled)
        .Select(axis => new KeyValuePair<DeviceAxis, double>(axis,
            profileEnabled && profile.TryGetValue(axis.Name, out var setting)
                ? setting.Minimum + (setting.Maximum - setting.Minimum) * Math.Clamp(values[axis.Name], 0, 1)
                : values[axis.Name]));
    var legacy = offload ? DeviceAxis.ToString(legacyValues) : DeviceAxis.ToString(legacyValues, elapsed);
    var frame = new OutputFrame(TimeSpan.Zero, values, elapsed);
    var linux = TCodeFormatter.Format(profileEnabled ? policy.Apply(frame) : frame, new()
        { OutputPrecision = precision, OffloadElapsedTime = offload });
    Console.WriteLine(JsonSerializer.Serialize(new { precision, profileEnabled, offload, elapsed, values, legacy, linux }));
}
