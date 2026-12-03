#!/usr/bin/env python3
"""Bind Linux self-contained release archives to a frozen service, and smoke-test the x64 package."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import secrets
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
ASSEMBLIES = tuple(f"MultiFunPlayer.{x}.dll" for x in ("Core", "Application", "Infrastructure", "Server"))
ELF_MACHINE = {"linux-x64": 62, "linux-arm64": 183}


def digest(file):
    with file.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def elf_machine(path):
    with path.open("rb") as file:
        header = file.read(20)
    if len(header) != 20 or header[:6] != b"\x7fELF\x02\x01":
        raise ValueError(f"expected little-endian ELF64: {path.name}")
    return int.from_bytes(header[18:20], "little")



def web_tree(root):
    if not root.is_dir() or root.is_symlink():
        raise ValueError("expected a standalone wwwroot directory")
    files = {}
    for path in sorted(root.rglob("*")):
        if path.is_symlink():
            raise ValueError(f"unexpected symlink in Web payload: {path.relative_to(root)}")
        if path.is_file():
            files[path.relative_to(root).as_posix()] = digest(path)
    return files


def check_web_payload(frozen, published):
    expected, actual = web_tree(frozen), web_tree(published)
    if expected != actual:
        missing = sorted(expected.keys() - actual.keys())
        extra = sorted(actual.keys() - expected.keys())
        modified = sorted(key for key in actual.keys() & expected.keys() if actual[key] != expected[key])
        raise ValueError(f"Web payload differs from frozen build: missing={missing}, extra={extra}, modified={modified}")
    return actual

def check_archive(path, rid, freeze, extract, dotnet, comparator, record):
    hash_file = path.with_name(path.name + ".sha256")
    recorded = hash_file.read_text(encoding="utf-8").split()
    actual = digest(path)
    if recorded != [actual, path.name]:
        raise ValueError(f"{rid} archive checksum did not match its sidecar")
    record["archiveSha256"] = actual
    with tarfile.open(path, "r:gz") as archive:
        archive.extractall(extract, filter="data")
    record["elfMachines"] = {name: elf_machine(extract / name) for name in ("MultiFunPlayer.Server", "libcoreclr.so")}
    if any(machine != ELF_MACHINE[rid] for machine in record["elfMachines"].values()):
        raise ValueError(f"{rid} archive contains the wrong apphost or runtime architecture")
    record["assemblies"] = {}
    for name in ASSEMBLIES:
        frozen, published = freeze / name, extract / name
        item = record["assemblies"][name] = {"frozen": digest(frozen), "archive": digest(published)}
        if item["frozen"] != item["archive"]:
            if name != "MultiFunPlayer.Server.dll":
                raise ValueError(f"{rid} does not use frozen {name}")
            result = subprocess.run([dotnet, comparator, frozen, published], capture_output=True, timeout=15)
            item["managedMethods"] = json.loads(result.stdout)
            if result.returncode:
                raise ValueError(f"{rid} Server.dll has managed method differences")
    record["webEntrySha256"] = {}
    entry = (extract / "wwwroot/index.html").read_bytes()
    paths = ["index.html"] + [asset.decode("ascii") for asset in re.findall(rb'(?:src|href)="\./(assets/[-\w.]+)"', entry)]
    if len(paths) < 3:
        raise ValueError(f"{rid} index.html does not reference a built Web entry")
    payload = check_web_payload(freeze / "wwwroot", extract / "wwwroot")
    for name in paths:
        if name not in payload:
            raise ValueError(f"{rid} Web entry refers to missing asset: {name}")
        record["webEntrySha256"][name] = payload[name]
    record["webPayloadSha256"] = payload


def x64_smoke(app, state, output, record):
    if platform.system() != "Linux" or platform.machine() not in ("x86_64", "AMD64"):
        raise ValueError("native apphost smoke requires x64 Linux")
    token = secrets.token_urlsafe(36)
    env = {k: v for k, v in os.environ.items() if not k.startswith(("DOTNET_", "ASPNETCORE_", "TRIM_", "MFP_"))}
    env.update(ASPNETCORE_URLS="http://127.0.0.1:0", MFP_AUTH_TOKEN=token, MFP_PLAYBACK_PROFILE="portable")
    env.update({f"MFP_{name.upper()}_ROOT": str(state / name) for name in ("config", "keys", "logs", "scripts")})
    log = output.with_suffix(".x64-server.log")
    acceptance = output.with_suffix(".x64-acceptance.json")
    record["acceptanceFile"] = acceptance.name
    with log.open("wb") as sink:
        process = subprocess.Popen([app / "MultiFunPlayer.Server"], cwd=app, env=env, stdout=sink, stderr=subprocess.STDOUT)
    try:
        deadline = time.monotonic() + 35
        while time.monotonic() < deadline:
            if process.poll() is not None:
                raise RuntimeError(f"archive apphost exited early: {process.returncode}")
            match = re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", log.read_text(errors="replace"))
            if match:
                url = match.group(1)
                try:
                    with urllib.request.urlopen(url + "/health/live", timeout=2) as response:
                        if response.status == 200:
                            break
                except OSError:
                    pass
            time.sleep(.1)
        else:
            raise RuntimeError("archive apphost did not become live")
        subprocess.run([sys.executable, ROOT / "tools/run-target-acceptance.py", "--base-url", url, "--output", acceptance],
                       env=env | {"MFP_ACCEPTANCE_TOKEN": token}, check=True, timeout=60)
    finally:
        if process.poll() is None:
            process.terminate()
        try:
            record["nativeExitCode"] = process.wait(10)
        except subprocess.TimeoutExpired:
            process.kill()
            record["nativeExitCode"] = process.wait(5)
    if record["nativeExitCode"] != 0:
        raise RuntimeError("archive apphost did not shut down gracefully")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--frozen", type=Path, required=True, help="frozen server directory containing DLLs and wwwroot")
    parser.add_argument("--x64", type=Path, required=True)
    parser.add_argument("--arm64", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    report = {"result": "fail", "scope": "Linux archive provenance and x64 native HTTP; ARM64 cross-publish only; no fnOS",
              "frozen": str(args.frozen.resolve()), "platforms": {}}
    try:
        with tempfile.TemporaryDirectory(prefix="mfp-publish-provenance-") as temp:
            root = Path(temp)
            project = ROOT / "tools/ManagedMethodParity/ManagedMethodParity.csproj"
            with output.with_suffix(".comparator-build.log").open("wb") as sink:
                subprocess.run([args.dotnet, "build", project, "-c", "Release", "-o", root / "probe", "--nologo"],
                               stdout=sink, stderr=subprocess.STDOUT, check=True, timeout=90)
            comparator = root / "probe/ManagedMethodParity.dll"
            for rid, path in (("linux-x64", args.x64), ("linux-arm64", args.arm64)):
                item = report["platforms"][rid] = {}
                extract = root / rid
                extract.mkdir()
                check_archive(path, rid, args.frozen, extract, args.dotnet, comparator, item)
            x64_smoke(root / "linux-x64", root / "state", output, report["platforms"]["linux-x64"])
        report["result"] = "pass"
    except (OSError, ValueError, TypeError, RuntimeError, tarfile.TarError, subprocess.SubprocessError) as error:
        report["error"] = str(error)
    output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {output}")
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
