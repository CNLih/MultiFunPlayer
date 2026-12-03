#!/usr/bin/env python3
"""Compare original desktop interpolation code with the frozen Linux route evaluator."""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import json
import math
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as xml

ROOT = Path(__file__).resolve().parents[1]
REVISION = "daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1"
LEGACY = ["Common/Keyframe.cs", "Common/KeyframeCollection.cs", "Common/Utils/MathUtils.cs"]
PRODUCT = ("MultiFunPlayer.Core", "MultiFunPlayer.Application")
MODES = ("Linear", "Pchip", "Makima", "Step")
LIMIT = 1e-6


def sha(file):
    with file.open("rb") as handle:
        return hashlib.file_digest(handle, "sha256").hexdigest()


def audit(path):
    cases = {mode: {"kernelRows": 0, "routedRows": 0, "missingRows": 0, "mismatches": 0,
                    "maxRawAbsError": 0.0, "maxFinalAbsError": 0.0} for mode in MODES}
    examples = []
    with path.open(encoding="utf-8") as handle:
        for line in handle:
            row = json.loads(line)
            group = cases[row["mode"]]
            stage = row["stage"]
            group[stage + "Rows"] += 1
            if stage == "routed" and row["reference"] is None:
                group["missingRows"] += 1
            fields = [("reference", "candidate", "maxRawAbsError")]
            if stage == "routed":
                fields.append(("referenceFinal", "candidateFinal", "maxFinalAbsError"))
            for ref, cand, maximum in fields:
                a, b = row[ref], row[cand]
                if a is None and b is None:
                    continue
                if (type(a) in (int, float) and type(b) in (int, float)
                        and math.isfinite(a) and math.isfinite(b)):
                    delta = abs(a-b)
                    group[maximum] = max(group[maximum], delta)
                    if delta <= LIMIT:
                        continue
                group["mismatches"] += 1
                if len(examples) < 10:
                    examples.append({"field": cand, **row})
    if any(x["kernelRows"] != 975 or x["routedRows"] < 25_000 or x["missingRows"] == 0 for x in cases.values()):
        raise ValueError("incomplete interpolation fixture (mode, boundaries or sample matrix missing)")
    return cases, examples


def run(args, result):
    binaries = {name: args.frozen.resolve() / (name + ".dll") for name in PRODUCT}
    result["candidateAssemblySha256"] = {p.name: sha(p) for p in binaries.values()}
    result["legacySourceSha256"] = {}
    sources = sorted(Path(__file__).with_name("PlaybackMathParity").glob("*.cs"))
    result["fixturesSha256"] = {p.name: sha(p) for p in [*sources, Path(__file__)]}
    with tempfile.TemporaryDirectory(prefix="mfp-playback-math-") as directory:
        work = Path(directory)
        for item in LEGACY:
            out = work / Path(item).name
            out.write_bytes(subprocess.check_output(["git", "show", f"{REVISION}:Source/MultiFunPlayer/{item}"], cwd=ROOT, timeout=10))
            result["legacySourceSha256"][item] = sha(out)
        for source in sources:
            shutil.copyfile(source, work / source.name)
        project = xml.Element("Project", Sdk="Microsoft.NET.Sdk")
        props = xml.SubElement(project, "PropertyGroup")
        for key, value in (("OutputType", "Exe"), ("TargetFramework", "net10.0"), ("ImplicitUsings", "enable"), ("NuGetAudit", "false")):
            xml.SubElement(props, key).text = value
        refs = xml.SubElement(project, "ItemGroup")
        for name, file in binaries.items():
            item = xml.SubElement(refs, "Reference", Include=name)
            xml.SubElement(item, "HintPath").text = str(file)
            if name == PRODUCT[0]:
                xml.SubElement(item, "Aliases").text = "frozenCore"
        csproj = work / "MathHarness.csproj"
        xml.ElementTree(project).write(csproj, encoding="utf-8")
        built = work / "out"
        with args.output.with_suffix(".build.log").open("wb") as log:
            subprocess.run([args.dotnet, "build", str(csproj), "-c", "Release", "-o", str(built), "--nologo"],
                           cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, check=True, timeout=90)
        for name, expected in result["candidateAssemblySha256"].items():
            if sha(built / name) != expected:
                raise ValueError("compiled fixture copied a different candidate assembly")
        vectors = args.output.with_suffix(".vectors.jsonl")
        with vectors.open("wb") as trace, args.output.with_suffix(".run.log").open("wb") as log:
            subprocess.run([args.dotnet, str(built / "MathHarness.dll")], cwd=ROOT, stdout=trace,
                           stderr=log, check=True, timeout=60)
    cases, examples = audit(vectors)
    result.update(cases=cases, examples=examples, traceSha256=sha(vectors),
                  result="fail" if any(x["mismatches"] for x in cases.values()) else "pass")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--frozen", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"schemaVersion": 1, "scope": "legacy-source-interpolation-plus-WPF-pre-output-formula-vs-Linux-routed-math",
              "legacyRevision": REVISION, "tolerance": LIMIT, "startedAtUtc": datetime.now(timezone.utc).isoformat(), "result": "error"}
    try:
        run(args, report)
    except (ValueError, OSError, KeyError, subprocess.SubprocessError) as error:
        report["error"] = str(error)
    report["endedAtUtc"] = datetime.now(timezone.utc).isoformat()
    args.output.write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return {"pass": 0, "fail": 1, "error": 2}[report["result"]]


if __name__ == "__main__":
    raise SystemExit(main())
