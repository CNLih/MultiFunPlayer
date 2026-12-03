#!/usr/bin/env python3
"""Byte-compare frozen portable TCode formatting with the exact legacy DeviceAxis source."""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as xml

ROOT = Path(__file__).resolve().parents[1]
BASELINE = "daf8e3aa5b6f67bea4b0ed7153ebdff30b79e0f1"
LEGACY = "Source/MultiFunPlayer/Common/DeviceAxis.cs"
PRODUCT = ("MultiFunPlayer.Core", "MultiFunPlayer.Application", "MultiFunPlayer.Infrastructure")
PRECISIONS = (4, 3)
VECTORS = 2 * 2 * 6 * 11


def sha(file):
    return hashlib.sha256(file.read_bytes()).hexdigest()


def execute(args, report):
    frozen = args.frozen.resolve(strict=True)
    files = {name: frozen / (name + ".dll") for name in PRODUCT}
    hashes = {file.name: sha(file) for file in files.values()}
    report["productAssemblySha256"] = hashes
    fixture_files = sorted(Path(__file__).with_name("TCodeParity").glob("*.cs"))
    report["fixtureSourceSha256"] = {file.name: sha(file) for file in fixture_files}
    vectors_path = args.output.with_suffix(".vectors.jsonl")
    with tempfile.TemporaryDirectory(prefix="mfp-tcode-format-parity-") as temp:
        temp = Path(temp)
        original = temp / "DeviceAxis.cs"
        original.write_bytes(subprocess.check_output(["git", "show", f"{BASELINE}:{LEGACY}"], cwd=ROOT, timeout=10))
        report["legacySourceSha256"] = sha(original)
        for source in fixture_files:
            shutil.copyfile(source, temp / source.name)
        project = xml.Element("Project", Sdk="Microsoft.NET.Sdk")
        props = xml.SubElement(project, "PropertyGroup")
        for key, value in (("OutputType", "Exe"), ("TargetFramework", "net10.0"), ("ImplicitUsings", "enable"),
                           ("NuGetAudit", "false")):
            xml.SubElement(props, key).text = value
        references = xml.SubElement(project, "ItemGroup")
        for name, file in files.items():
            item = xml.SubElement(references, "Reference", Include=name)
            xml.SubElement(item, "HintPath").text = str(file)
            if name == PRODUCT[0]:
                xml.SubElement(item, "Aliases").text = "frozenCore"
        csproj = temp / "Harness.csproj"
        xml.ElementTree(project).write(csproj, encoding="utf-8")
        command = [args.dotnet, "build", str(csproj), "-c", "Release", "-o", str(temp / "built"), "--nologo"]
        with args.output.with_suffix(".build.log").open("wb") as log:
            subprocess.run(command, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, check=True, timeout=90)
        built = temp / "built"
        for name, expected in hashes.items():
            if sha(built / name) != expected:
                raise ValueError(f"harness copied a different frozen binary: {name}")
        with vectors_path.open("w", encoding="utf-8") as evidence:
            for precision in PRECISIONS:
                output = subprocess.check_output([args.dotnet, str(built / "Harness.dll"), str(precision)],
                                                 cwd=ROOT, encoding="utf-8", timeout=30)
                rows = [json.loads(line) for line in output.splitlines()]
                if len(rows) != VECTORS or any(row["precision"] != precision for row in rows):
                    raise ValueError(f"unexpected vector count or precision for {precision}")
                if any(row["profileEnabled"] and ("R0" in row["legacy"] or "R0" in row["linux"]) for row in rows):
                    raise ValueError("disabled R0 emitted a command")
                evidence.write(output)
                mismatches = [row for row in rows if row["legacy"].encode() != row["linux"].encode()]
                report["precisionCases"][str(precision)] = {"vectors": len(rows), "byteMismatches": len(mismatches),
                                                           "examples": mismatches[:3]}
    report["vectorsSha256"] = sha(vectors_path)
    report["result"] = "fail" if any(case["byteMismatches"] for case in report["precisionCases"].values()) else "pass"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--frozen", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"schemaVersion": 1, "scope": "linux-compiled-legacy-deviceaxis-vs-frozen-portable-fixed-formatting",
              "legacyRevision": BASELINE, "legacySource": LEGACY, "startedAtUtc": datetime.now(timezone.utc).isoformat(),
              "result": "error", "precisionCases": {}}
    try:
        execute(args, report)
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        report["error"] = str(error)
    report["endedAtUtc"] = datetime.now(timezone.utc).isoformat()
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return {"pass": 0, "fail": 1, "error": 2}[report["result"]]


if __name__ == "__main__":
    raise SystemExit(main())
