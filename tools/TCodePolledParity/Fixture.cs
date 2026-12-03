extern alias frozenCore;
using System.Globalization;
using System.Text.Json;
using MultiFunPlayer.Application;
using MultiFunPlayer.Common;
using MultiFunPlayer.Infrastructure.Output;

#if VERIFY_PRODUCER
if (args[0] == "producer")
{
    ProducerTrace.Run();
    return;
}
#endif
if (args[0] == "delivery")
{
    var first = new BroadcastEvent<DeviceAxisValueEvent>();
    var other = new BroadcastEvent<DeviceAxisValueEvent>();
    BroadcastEvent<DeviceAxisValueEvent>[] axes = [first, other];
    foreach (var input in axes) { input.RegisterContext("fast"); input.RegisterContext("slow"); }
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        first.Set(new(1, .1));
        var fastFirst = first.WaitOne("fast", timeout.Token).Value.TargetValue;
        other.Set(new(9, .1));
        first.Set(new(2, .1));
        first.Set(new(3, .1));
        var slowFirst = BroadcastEvent<DeviceAxisValueEvent>.WaitAny(axes, "slow", timeout.Token);
        var slowOther = BroadcastEvent<DeviceAxisValueEvent>.WaitAny(axes, "slow", timeout.Token);
        var fastLatest = BroadcastEvent<DeviceAxisValueEvent>.WaitAny(axes, "fast", timeout.Token);
        var fastOther = BroadcastEvent<DeviceAxisValueEvent>.WaitAny(axes, "fast", timeout.Token);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var emptyWaitCancelled = false;
        try { BroadcastEvent<DeviceAxisValueEvent>.WaitAny(axes, "slow", cancelled.Token); }
        catch (OperationCanceledException) { emptyWaitCancelled = true; }
        Console.WriteLine(JsonSerializer.Serialize(new { fastFirst, slowFirstAxis = slowFirst.Index,
            slowLatestOnAxis = slowFirst.Value.TargetValue, slowOtherAxis = slowOther.Index,
            slowOtherValue = slowOther.Value.TargetValue, fastLatestOnAxis = fastLatest.Value.TargetValue,
            fastOtherValue = fastOther.Value.TargetValue, emptyWaitCancelled }));
    }
    finally { foreach (var input in axes) { input.UnregisterContext("fast"); input.UnregisterContext("slow"); } }
    return;
}

var precision = int.Parse(args[0], CultureInfo.InvariantCulture);
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
DeviceAxis.InitializeFromDevice(new() { OutputPrecision = precision, Axes = [new() { Name = "L0" }] });
frozenCore::MultiFunPlayer.Common.DeviceAxis.InitializeDefaults();
var axis = DeviceAxis.All[0];
var keys = new List<Keyframe> { new(1, .2), new(1.5, .9), new(1.75, .1) };
Scenario[] scenarios = [
    new("first-boundary-no-from", -2, -1, false, false, null, .2, null),
    new("forward-target", -1, 0, false, false, null, .9, .5),
    new("decreasing-value-target", 0, 1, false, false, null, .1, .25),
    new("backward-seek-picks-new-next-key", 1, 0, false, false, null, .9, .5),
    new("unchanged-index", 1, 1, false, false, null, null, null),
    new("forward-speed-limit", -1, 0, false, false, .4, .4, .5),
    new("reverse-speed-limit", 0, 1, false, false, .4, .8, .25),
    new("speed-limit-not-reached", -1, 0, false, false, 4, .9, .5),
    new("home-wins-over-index", -1, 0, false, true, .4, .35, .375),
    new("already-homing-no-new-event", 0, 0, true, true, null, null, null),
    new("left-home-changed-index", 0, 1, true, false, null, .1, .25),
    new("tail-without-target", 1, 2, false, false, null, null, null),
    new("tail-speed-limited-without-target", 1, 2, false, false, .4, null, null),
    new("after-script-index", 2, int.MaxValue, false, false, null, null, null),
];
foreach (var scenario in scenarios)
foreach (var shape in new[] { "identity", "mapped", "disabled" })
{
    var settings = shape switch {
        "mapped" => new DeviceAxisSettings { Minimum = .2, Maximum = .8 },
        "disabled" => new DeviceAxisSettings { Enabled = false },
        _ => new DeviceAxisSettings(),
    };
    var ev = LegacyEvents.Make(keys, scenario);
    var windowsSource = ev is null ? "" : LegacyWire.Encode(axis, ev, settings);
    double? target = Finite(ev?.TargetValue);
    double? duration = Finite(ev?.Duration);
    var comparable = ev is null || target is null || duration is > 0;
    var bytes = comparable && settings.Enabled && target is { } value && duration is { } length
        ? TCodeFormatter.Format(new(TimeSpan.Zero, new Dictionary<string, double> { ["L0"] = value }, length * 1000),
            new TCodeFormattingOptions { OutputPrecision = precision }, length * 1000)
        : "";
    if (comparable && settings.Enabled && target is { } mapped && duration is { } elapsed && shape == "mapped")
    {
        var policy = new TCodeAxisPolicy(new Dictionary<string, TCodeAxisSettings> { ["L0"] = new(true, .2, .8) });
        var frame = new OutputFrame(TimeSpan.Zero, new Dictionary<string, double> { ["L0"] = mapped }, elapsed * 1000);
        bytes = TCodeFormatter.Format(policy.Apply(frame), new TCodeFormattingOptions { OutputPrecision = precision });
    }
    Console.WriteLine(JsonSerializer.Serialize(new { precision, scenario = scenario.Name, shape,
        scenario.ExpectedTarget, scenario.ExpectedDuration, target, duration, eventKind = ev?.GetType().Name,
        comparable, windowsSource, portableBytesWhenGivenEvent = comparable ? bytes : null }));
}
static double? Finite(double? x) => x is { } value && double.IsFinite(value) ? value : null;

internal sealed record Scenario(string Name, int LastIndex, int Index, bool LastIsHoming, bool IsHoming,
    double? Limit, double? ExpectedTarget, double? ExpectedDuration);
