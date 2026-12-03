#!/usr/bin/env python3
"""Compare fixed Windows source D07 algorithms with actual frozen route frames on Linux."""
import argparse
from collections import defaultdict
import hashlib
import json
import math
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as xml

ROOT = Path(__file__).resolve().parents[1]
REF = "daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1"
LEGACY = ("Common/Utils/MathUtils.cs", "Common/Utils/WpfInterpolation.cs", "UI/Controls/ViewModels/ScriptViewModel.cs")


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def audit(vectors):
    groups = defaultdict(lambda: dict(frames=0, numericMismatches=0, smartStateMismatches=0,
                                       speedStateMismatches=0, capViolations=0, maximumAbsError=0.0))
    examples = {}
    seen = set()
    for line in vectors.read_text(encoding="utf-8").splitlines():
        frame = json.loads(line)
        if not math.isclose(frame["raw"], frame["candidateRaw"], abs_tol=1e-12, rel_tol=0):
            raise ValueError("fixture did not feed matching raw inputs")
        key = "/".join((frame["dependency"], frame["controlledAxis"], "custom" if frame["custom"] else "default"))
        identity = (key, frame["mode"], frame["limit"], frame["tick"])
        if identity in seen:
            raise ValueError("duplicate fixture tick")
        seen.add(identity)
        stats = groups[key]
        delta = abs(frame["reference"] - frame["candidate"])
        stats["frames"] += 1
        stats["maximumAbsError"] = max(stats["maximumAbsError"], delta)
        flags = (delta > 1e-6, frame["referenceSmart"] != frame["candidateSmart"],
                 frame["referenceSpeed"] != frame["candidateSpeed"], frame["capExceeded"])
        for field, flag in zip(("numericMismatches", "smartStateMismatches", "speedStateMismatches", "capViolations"), flags, strict=True):
            stats[field] += flag
        if any(flags):
            examples.setdefault(key, frame)
    expected = {(f"{dependency}/{axis}/{curve}", mode, limit, tick)
                for dependency in ("none", "constant", "varying", "unavailable")
                for axis in ("L0", "R0")
                for curve in (("default", "custom") if dependency in ("constant", "varying") else ("default",))
                for mode in ("Value", "Speed") for limit in (False, True) for tick in range(12)}
    if seen != expected:
        raise ValueError("incomplete scenario matrix")
    fields = ("numericMismatches", "smartStateMismatches", "speedStateMismatches", "capViolations")
    return dict(cases=dict(groups), firstMismatch=examples, traceSha256=sha(vectors),
                result="fail" if any(stats[field] for stats in groups.values() for field in fields) else "pass")


def run(args, report):
    binaries = [args.frozen.resolve() / f"MultiFunPlayer.{part}.dll" for part in ("Core", "Application")]
    report["candidateAssemblySha256"] = {p.name: sha(p) for p in binaries}
    fixture = ROOT / "tools/PlaybackLimitsParity/Fixture.cs"
    shim = ROOT / "tools/PlaybackMathParity/LegacyInterop.cs"
    report["harnessSha256"] = {file.name: sha(file) for file in (fixture, shim, Path(__file__))}
    with tempfile.TemporaryDirectory(prefix="mfp-legacy-limits-") as directory:
        work = Path(directory)
        legacy = {src: subprocess.check_output(["git", "show", f"{REF}:Source/MultiFunPlayer/{src}"], cwd=ROOT, timeout=10)
                  for src in LEGACY}
        report["legacySourceSha256"] = {src: hashlib.sha256(value).hexdigest() for src, value in legacy.items()}
        for src in LEGACY[:2]:
            (work / Path(src).name).write_bytes(legacy[src])
        view_model = legacy[LEGACY[2]].decode("utf-8")
        lines = view_model.splitlines(keepends=True)
        start, = (i for i, line in enumerate(lines) if line == "                void UpdateSmartLimit()\n")
        stop, = (i for i, line in enumerate(lines) if line == "        void UpdateUi()\n")
        methods = "".join(lines[start:stop - 3])
        if not methods.endswith("                    context.IsSpeedLimited = SpeedLimitInternal();\n                }\n"):
            raise ValueError("unexpected original limiter source boundary")
        (work / "LegacyLimits.cs").write_text('''using MultiFunPlayer.Common;
internal static class LegacyLimits
{
    public static AxisContext Evaluate(double value, double previous, double input, double deltaTime, FixtureSettings settings)
    {
        var context = new AxisContext(value, previous);
        var AxisStates = new Dictionary<string, AxisState>();
        if (settings.SmartLimitInputAxis is { } axis) AxisStates[axis] = new AxisState(input);
        UpdateSmartLimit();
        SpeedLimit();
        return context;
''' + methods + "    }\n}\n", encoding="utf-8")
        for path in (fixture, shim):
            shutil.copyfile(path, work / path.name)
        project = xml.Element("Project", Sdk="Microsoft.NET.Sdk")
        props = xml.SubElement(project, "PropertyGroup")
        for key, value in (("OutputType", "Exe"), ("TargetFramework", "net10.0"), ("ImplicitUsings", "enable"), ("Nullable", "enable"), ("NuGetAudit", "false")):
            xml.SubElement(props, key).text = value
        refs = xml.SubElement(project, "ItemGroup")
        for binary in binaries:
            node = xml.SubElement(refs, "Reference", Include=binary.stem)
            xml.SubElement(node, "HintPath").text = str(binary)
            if binary.stem.endswith(".Core"):
                xml.SubElement(node, "Aliases").text = "frozenCore"
        csproj = work / "Limits.csproj"
        xml.ElementTree(project).write(csproj, encoding="utf-8")
        built = work / "out"
        with args.output.with_suffix(".build.log").open("wb") as log:
            subprocess.run([args.dotnet, "build", csproj, "-c", "Release", "-o", built, "--nologo"], stdout=log,
                           stderr=subprocess.STDOUT, check=True, timeout=90)
        if any(sha(built / b.name) != report["candidateAssemblySha256"][b.name] for b in binaries):
            raise ValueError("fixture loaded a different assembly")
        vectors = args.output.with_suffix(".vectors.jsonl")
        with vectors.open("wb") as trace, args.output.with_suffix(".run.log").open("wb") as log:
            subprocess.run([args.dotnet, built / "Limits.dll"], stdout=trace, stderr=log, check=True, timeout=30)
    report.update(audit(vectors))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--frozen", required=True, type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = dict(result="error", legacyRevision=REF, tolerance=1e-6,
                  scope="Frozen Linux RoutePlaybackSession vs original source limiter stages; no WPF runtime or hardware")
    try:
        run(args, report)
    except (OSError, ValueError, TypeError, KeyError, subprocess.SubprocessError) as error:
        report["error"] = str(error)
    args.output.write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return {"pass": 0, "fail": 1, "error": 2}[report["result"]]


if __name__ == "__main__":
    raise SystemExit(main())
