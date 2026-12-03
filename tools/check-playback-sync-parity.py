#!/usr/bin/env python3
"""Compare fixed original synchronization kernel and paired event policies with frozen routes."""
import argparse
from collections import defaultdict
import hashlib
import importlib.util
import json
import math
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as xml

SPEC = importlib.util.spec_from_file_location("limits", Path(__file__).with_name("check-playback-limits-parity.py"))
limits = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(limits)


def mismatch(a, b):
    if a is None or b is None:
        return a is not b
    return not math.isclose(a, b, abs_tol=1e-6, rel_tol=0)


def compare(path, auto_home=False):
    groups = defaultdict(lambda: dict(samples=0, numeric=0, syncFlag=0, homeFlag=0, maxError=0, firstMismatch=None))
    with path.open(encoding="utf-8") as source:
        for line in source:
            row = json.loads(line)
            if auto_home:
                key = "/".join(str(row[k]) for k in ("scenario", "axisName", "format", "allowInside", "syncWithHome"))
            else:
                key = f"{row['scenario']}/{'on' if row['enabled'] else 'off'}/{row['duration']}s"
            stat = groups[key]
            if row["tick"] != stat["samples"] or mismatch(row["referenceRaw"], row["candidateRaw"]):
                raise ValueError(f"fixture input mismatch: {row}")
            stat["samples"] += 1
            a, b = row["reference"], row["candidate"]
            if a is not None and b is not None:
                stat["maxError"] = max(stat["maxError"], abs(a - b))
            status = mismatch(a, b)
            state = row["referenceSync"] != row["candidateSync"]
            stat["numeric"] += status
            stat["syncFlag"] += state
            home = auto_home and row["referenceHome"] != row["candidateHome"]
            stat["homeFlag"] += home
            if (status or state or home) and stat["firstMismatch"] is None:
                stat["firstMismatch"] = row
    cases, samples = (160, 991) if auto_home else (30, 4102)
    if len(groups) != cases or any(item["samples"] != samples for item in groups.values()):
        raise ValueError("incomplete event matrix")
    return dict(cases=dict(groups), traceSha256=limits.sha(path),
                result="fail" if any(item["numeric"] or item["syncFlag"] or item["homeFlag"] for item in groups.values()) else "pass")


def run(args, report):
    paths = [args.frozen.resolve() / f"MultiFunPlayer.{name}.dll" for name in ("Core", "Application")]
    report["candidateAssemblySha256"] = {file.name: limits.sha(file) for file in paths}
    fixture_directory = "PlaybackAutoHomeParity" if args.auto_home else "PlaybackSyncParity"
    fixture = limits.ROOT / "tools" / fixture_directory / "Fixture.cs"
    shim = limits.ROOT / "tools/PlaybackMathParity/LegacyInterop.cs"
    report["harnessSha256"] = {file.name: limits.sha(file) for file in (fixture, shim, Path(__file__))}
    with tempfile.TemporaryDirectory(prefix="mfp-sync-parity-") as temp:
        work = Path(temp)
        source = {name: subprocess.check_output(["git", "show", f"{limits.REF}:Source/MultiFunPlayer/{name}"],
                                                cwd=limits.ROOT, timeout=10) for name in (limits.LEGACY[0], limits.LEGACY[2])}
        report["sourceSha256"] = {name: hashlib.sha256(value).hexdigest() for name, value in source.items()}
        body = source[limits.LEGACY[2]].decode("utf-8")
        match, = re.findall(r"^                void UpdateSync\(\)\n                \{.*?^                \}", body, re.M | re.S)
        home, = re.findall(r"^                bool CheckIfAutoHomeAllowed\(\)\n.*?(?=^                void UpdateSmartLimit\(\))", body, re.M | re.S)
        progress, = re.findall(r"^    private double GetSyncProgress.*;$", body, re.M)
        (work / "MathUtils.cs").write_bytes(source[limits.LEGACY[0]])
        for file in (fixture, shim):
            shutil.copyfile(file, work / file.name)
        (work / "LegacySync.cs").write_text('''using MultiFunPlayer.Common;
internal sealed class LegacySync(double duration)
{
    private readonly SyncPolicy SyncSettings = new(duration);
    private readonly AxisState state = new();
    private readonly TickContext context = new();
    public bool Active => state.SyncTime > 0;
    public bool AutoHoming => context.IsAutoHoming;
    public void Trigger() => state.SyncTime = SyncSettings.Duration;
    public double? Step(double? scriptValue, double deltaTime)
    {
        var axis = new Axis(.5);
        context.Value = scriptValue ?? context.LastValue;
        UpdateSync();
        context.LastValue = context.Value;
        return double.IsFinite(context.Value) ? context.Value : null;
''' + match + "\n    }\n" + progress + '''
    public double? StepAutoHome(double? scripted, double deltaTime, double axisDefault, bool IsPlaying, bool inside,
        bool enabled, double delay, double length, double target, bool allowInside, bool SyncOnAutoHomeStartEnd)
    {
        var axis = new Axis(axisDefault);
        var settings = new HomePolicy(enabled, delay, length, target, allowInside);
        context.Value = context.LastValue;
        context.ScriptValue = scripted ?? double.NaN;
        context.InsideScript = inside;
        var priorHoming = context.IsAutoHoming;
        var autoHomeAllowed = CheckIfAutoHomeAllowed();
        if (!autoHomeAllowed) ResetAutoHome();
        if (scripted is { } value) context.Value = value;
        if (autoHomeAllowed) UpdateAutoHome();
        if (SyncOnAutoHomeStartEnd && priorHoming && !context.IsAutoHoming) Trigger();
        UpdateSync();
        context.LastValue = context.Value;
        context.LastScriptValue = context.ScriptValue;
        return double.IsFinite(context.Value) ? context.Value : null;
''' + match + "\n" + home + '''
    }
    private sealed record Axis(double DefaultValue);
    private sealed record SyncPolicy(double Duration);
    private sealed record HomePolicy(bool AutoHomeEnabled, double AutoHomeDelay, double AutoHomeDuration,
        double AutoHomeTargetValue, bool AutoHomeInsideScript)
    {
        public string SelectedMotionProvider => null;
    }
    private sealed class AxisState {
        public double SyncTime { get; set; }
        public double AutoHomeTime { get; set; }
        public double AutoHomeStartValue { get; set; } = double.NaN;
    }
    private sealed class TickContext {
        public double LastValue { get; set; } = double.NaN;
        public double LastScriptValue { get; set; } = double.NaN;
        public double ScriptValue { get; set; }
        public double Value { get; set; }
        public bool IsAutoHoming { get; set; }
        public bool InsideScript { get; set; }
        public bool Invalid => !InsideScript;
        public bool IsScriptDirty => Math.Abs(ScriptValue - LastScriptValue) > 1e-6
            || double.IsFinite(ScriptValue) != double.IsFinite(LastScriptValue);
        public bool IsMotionProviderDirty => false;
        public bool IsTransitionDirty => false;
    }
}
''', encoding="utf-8")
        project = xml.Element("Project", Sdk="Microsoft.NET.Sdk")
        props = xml.SubElement(project, "PropertyGroup")
        for key, value in (("OutputType", "Exe"), ("TargetFramework", "net10.0"), ("ImplicitUsings", "enable"), ("NuGetAudit", "false")):
            xml.SubElement(props, key).text = value
        refs = xml.SubElement(project, "ItemGroup")
        for file in paths:
            ref = xml.SubElement(refs, "Reference", Include=file.stem)
            xml.SubElement(ref, "HintPath").text = str(file)
            if file.stem.endswith(".Core"):
                xml.SubElement(ref, "Aliases").text = "frozenCore"
        project_path = work / "SyncProbe.csproj"
        xml.ElementTree(project).write(project_path, encoding="utf-8")
        bin_path = work / "out"
        with args.output.with_suffix(".build.log").open("wb") as log:
            subprocess.run([args.dotnet, "build", project_path, "-c", "Release", "-o", bin_path, "--nologo"],
                           stdout=log, stderr=subprocess.STDOUT, check=True, timeout=90)
        if any(limits.sha(bin_path / p.name) != report["candidateAssemblySha256"][p.name] for p in paths):
            raise ValueError("compiled harness did not copy frozen assemblies")
        vectors = args.output.with_suffix(".vectors.jsonl")
        with vectors.open("wb") as trace, args.output.with_suffix(".run.log").open("wb") as log:
            subprocess.run([args.dotnet, bin_path / "SyncProbe.dll"], stdout=trace, stderr=log, check=True, timeout=40)
    report.update(compare(vectors, args.auto_home))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--frozen", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--auto-home", action="store_true", help="compare D06 auto-home and recovery instead of D05")
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = dict(result="error", scope="original source kernel plus explicit event fixture on frozen Linux route; no Windows runtime",
                  legacyRevision=limits.REF, notCovered=["standalone media resource change", "auto-home interaction", "WPF event timing", "TCP queue"])
    if args.auto_home:
        report.update(scope="original auto-home/sync source on Linux vs frozen route; no WPF runtime",
                      notCovered=["external transitions", "motion provider interaction", "physical device", "Windows WPF runtime"])
    try:
        run(args, report)
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as error:
        report["error"] = str(error)
    args.output.write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return {"pass": 0, "fail": 1, "error": 2}[report["result"]]


if __name__ == "__main__":
    raise SystemExit(main())
