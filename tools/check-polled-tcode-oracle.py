#!/usr/bin/env python3
"""Extract legacy polled event/TCP command source as a reference, not a portable polled implementation."""
import argparse
import importlib.util
import json
import math
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as xml

SPEC = importlib.util.spec_from_file_location("fixed", Path(__file__).with_name("check-tcode-format-parity.py"))
fixed = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(fixed)
PREFIX = "Source/MultiFunPlayer/"
FILES = ("Common/DeviceAxis.cs", "Common/IDeviceAxisValueProvider.cs", "Common/Keyframe.cs", "Common/Utils/MathUtils.cs",
         "UI/Controls/ViewModels/ScriptViewModel.cs", "OutputTarget/ViewModels/TcpOutputTarget.cs",
         "Common/BroadcastEvent.cs", "Common/Extensions.cs")


def equal(left, right):
    return left is right if left is None or right is None else math.isclose(left, right, abs_tol=1e-12, rel_tol=0)


def run(args, report):
    frozen = args.frozen.resolve(strict=True)
    files = {part: frozen / (part + ".dll") for part in fixed.PRODUCT}
    report["assemblySha256"] = {file.name: fixed.sha(file) for file in files.values()}
    shim = fixed.ROOT / "tools/TCodeParity/LegacyInputShim.cs"
    math_shim = fixed.ROOT / "tools/PlaybackMathParity/LegacyInterop.cs"
    fixture = fixed.ROOT / "tools/TCodePolledParity/Fixture.cs"
    producer = fixed.ROOT / "tools/TCodePolledParity/ProducerTrace.cs"
    inputs = (fixture, math_shim, producer) if args.verify_producer else (fixture, math_shim)
    report["harnessSha256"] = {str(p.resolve().relative_to(fixed.ROOT)): fixed.sha(p) for p in (*inputs, shim, Path(__file__))}
    with tempfile.TemporaryDirectory(prefix="mfp-polled-oracle-") as temp:
        root = Path(temp)
        source = {}
        for file in FILES:
            out = root / Path(file).name
            out.write_bytes(subprocess.check_output(["git", "show", f"{fixed.BASELINE}:{PREFIX}{file}"], cwd=fixed.ROOT, timeout=10))
            source[file] = out
        report["legacySha256"] = {name: fixed.sha(file) for name, file in source.items()}
        vm = source[FILES[4]].read_text(encoding="utf-8-sig")
        broadcast, = re.findall(r"^    private void BroadcastEvents\(\)\n    \{.*?^    \}", vm, re.M | re.S)
        tcp = source[FILES[5]].read_text(encoding="utf-8-sig")
        begin = tcp.index("                    var settings = AxisSettings[axis];", tcp.index("else if (UpdateType == DeviceAxisUpdateType.PolledUpdate)"))
        end = tcp.index("                }, token);", begin)
        if 'DeviceAxis.ToString(axis, value, duration * 1000)' not in tcp[begin:end]:
            raise ValueError("unexpected repository baseline callback body")
        extensions = source[FILES[7]].read_text(encoding="utf-8-sig")
        waits, = re.findall(r"^public static class WaitHandleExtensions\n\{.*?^\}", extensions, re.M | re.S)
        for file in (FILES[4], FILES[5], FILES[7]):
            source[file].unlink()
        (root / "LegacyWaitHandleExtensions.cs").write_text("namespace MultiFunPlayer.Common;\n" + waits + "\n", encoding="utf-8")
        # Add only the WPF settings fields directly read in the original TCP callback.
        shim_text = shim.read_text()
        before = "        public bool Enabled { get; set; } = true;"
        (root / shim.name).write_text(shim_text.replace(before, before + "\n        public double Minimum { get; set; }\n        public double Maximum { get; set; } = 1;"))
        for file in inputs:
            shutil.copyfile(file, root / file.name)
        (root / "LegacyCallbacks.cs").write_text('''using System.Text;
using MultiFunPlayer.Common;

internal sealed class LegacyEvents(List<Keyframe> keys, Scenario inputs)
{
    private readonly CaptureState _state = new();
    private readonly Model _model = new(new ScriptData(keys));
    private readonly EventSettings _settings = new(inputs.Limit.HasValue, inputs.Limit ?? 0);
    private bool LastIsAutoHoming => inputs.LastIsHoming;
    private bool IsAutoHoming => inputs.IsHoming;
    private int LastIndex => inputs.LastIndex;
    private int Index => inputs.Index;
    public static DeviceAxisValueEvent Make(List<Keyframe> keys, Scenario inputs)
    {
        var events = new LegacyEvents(keys, inputs);
        events.BroadcastEvents();
        return events._state.BroadcastEvent.Latest;
    }
''' + broadcast + '''
    private sealed class CaptureState { public EventSlot BroadcastEvent { get; } = new(); }
    private sealed class EventSlot
    {
        public DeviceAxisValueEvent Latest { get; private set; }
        public void Set(DeviceAxisValueEvent current) => Latest = current;
    }
    private sealed record Model(ScriptData Script);
    private sealed record ScriptData(List<Keyframe> Keyframes);
    private sealed record EventSettings(bool SpeedLimitEnabled, double SpeedLimitUnitsPerSecond)
    {
        public double AutoHomeTargetValue => .35;
        public double AutoHomeDuration => .375;
    }
}

internal static class LegacyWire
{
    public static string Encode(DeviceAxis axis, DeviceAxisValueEvent axisEvent, DeviceAxisSettings target)
    {
        using var stream = new MemoryStream();
        var client = new { Connected = true };
        var buffer = new byte[256];
        var Endpoint = new LocalEndpoint();
        var AxisSettings = new Dictionary<DeviceAxis, DeviceAxisSettings> { [axis] = target };
        Callback();
        return Encoding.UTF8.GetString(stream.ToArray());

        void Callback()
        {
''' + tcp[begin:end] + '''
        }
    }
    private sealed class LocalEndpoint { public string ToUriString() => "fixture"; }
    private static class Logger { public static void Trace(string format, params object[] values) { } }
}
''', encoding="utf-8")
        project = xml.Element("Project", Sdk="Microsoft.NET.Sdk")
        props = xml.SubElement(project, "PropertyGroup")
        for key, value in (("OutputType", "Exe"), ("TargetFramework", "net10.0"), ("ImplicitUsings", "enable"), ("NuGetAudit", "false")):
            xml.SubElement(props, key).text = value
        if args.verify_producer:
            xml.SubElement(props, "DefineConstants").text = "VERIFY_PRODUCER"
        references = xml.SubElement(project, "ItemGroup")
        for part, file in files.items():
            ref = xml.SubElement(references, "Reference", Include=part)
            xml.SubElement(ref, "HintPath").text = str(file)
            if part.endswith(".Core"):
                xml.SubElement(ref, "Aliases").text = "frozenCore"
        path = root / "Probe.csproj"
        xml.ElementTree(project).write(path, encoding="utf-8")
        built = root / "out"
        with args.output.with_suffix(".build.log").open("wb") as log:
            subprocess.run([args.dotnet, "build", path, "-c", "Release", "-o", built, "--nologo"], stdout=log,
                           stderr=subprocess.STDOUT, check=True, timeout=90)
        if any(fixed.sha(built / name) != digest for name, digest in report["assemblySha256"].items()):
            raise ValueError("compiled probe does not use the frozen binaries")
        vectors = args.output.with_suffix(".vectors.jsonl")
        with vectors.open("wb") as log:
            for precision in (3, 4):
                subprocess.run([args.dotnet, built / "Probe.dll", str(precision)], stdout=log, check=True, timeout=20)
        delivery = json.loads(subprocess.check_output([args.dotnet, built / "Probe.dll", "delivery"], timeout=20))
        if delivery != {"fastFirst": 1, "slowFirstAxis": 0, "slowLatestOnAxis": 3, "slowOtherAxis": 1,
                        "slowOtherValue": 9, "fastLatestOnAxis": 3, "fastOtherValue": 9, "emptyWaitCancelled": True}:
            raise ValueError(f"unexpected original latest-event delivery behavior: {delivery}")
        report["legacyDeliveryOracle"] = delivery
        if args.verify_producer:
            trace = args.output.with_suffix(".producer.jsonl")
            raw = subprocess.check_output([args.dotnet, built / "Probe.dll", "producer"], timeout=20)
            trace.write_bytes(raw)
            cases = [json.loads(line) for line in raw.splitlines()]
            if len(cases) != 17:
                raise ValueError("missing producer ticks")
            bad = []
            for case in cases:
                expected = case["referenceKind"]
                events = case["events"]
                if expected is None:
                    matched = not events
                else:
                    matched = len(events) == 1 and events[0]["Axis"] == "L0" and events[0]["kind"] == expected and (
                        equal(events[0]["TargetValue"], case["referenceTarget"])
                        and equal(events[0]["DurationSeconds"], case["referenceDuration"]))
                if not matched or (case["tick"] == "same-segment-seek" and not case["StartsNewTimeline"]):
                    bad.append(case)
            report["producer"] = {"ticks": len(cases), "mismatches": bad, "traceSha256": fixed.sha(trace)}

    rows = [json.loads(line) for line in vectors.read_text().splitlines()]
    if len(rows) != 84 or len({(row["precision"], row["scenario"], row["shape"]) for row in rows}) != 84:
        raise ValueError("incomplete event scenarios")
    mismatches = [row for row in rows if not (equal(row["ExpectedTarget"], row["target"]) and equal(row["ExpectedDuration"], row["duration"]))
                  or (row["comparable"] and row["windowsSource"] != row["portableBytesWhenGivenEvent"])]
    no_duration = [row for row in rows if not row["comparable"]]
    if len(no_duration) != 6 or any(row["scenario"] != "first-boundary-no-from" for row in no_duration):
        raise ValueError("first-boundary non-finite-duration edge missing")
    report.update(result="fail" if mismatches or report.get("producer", {}).get("mismatches") else "pass", sourceEvents=len(rows), comparableEncoderRows=len(rows)-len(no_duration),
                  matchingNonEmptyCommands=sum(bool(row["windowsSource"]) for row in rows if row["comparable"]),
                  mismatches=mismatches[:10], invalidDurationCases=no_duration, traceSha256=fixed.sha(vectors))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--frozen", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--verify-producer", action="store_true", help="also compare staged portable route producer; requires a build that exposes polled events")
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"result": "error", "legacyRevision": fixed.BASELINE,
              "scope": "original event selection and TCP callback compiled on Linux; portable encoding only with supplied event, not a portable event producer or WPF runtime"}
    if args.verify_producer:
        report["scope"] = "original source oracle and staged portable route events under virtual time; no portable polled dispatch, WPF runtime or hardware"
    try:
        run(args, report)
    except (OSError, ValueError, RuntimeError, KeyError, subprocess.SubprocessError) as error:
        report["error"] = str(error)
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return {"pass": 0, "fail": 1, "error": 2}[report["result"]]


if __name__ == "__main__":
    raise SystemExit(main())
