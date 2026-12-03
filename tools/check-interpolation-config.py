#!/usr/bin/env python3
"""Verify fresh defaults, legacy preservation and API persistence on actual Linux Server."""
import argparse
from contextlib import contextmanager
import importlib.util
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile


SPEC = importlib.util.spec_from_file_location("portable_soak", Path(__file__).with_name("run-portable-soak.py"))
soak = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(soak)
PICKS = {"L0": "Linear", "L1": "Pchip", "L2": "Makima", "R0": "Step"}


@contextmanager
def host(server, dotnet, root):
    base = f"http://127.0.0.1:{soak.free_port()}"
    token = secrets.token_urlsafe(24)
    env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_"))}
    env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token)
    env.update({f"MFP_{name.upper()}_ROOT": str(root / name) for name in ("config", "keys", "scripts", "logs")})
    with (root / "server.log").open("ab") as log:
        process = subprocess.Popen([dotnet, str(server)], cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)
    try:
        soak.wait_for_live(base, 12)
        yield lambda path, method="GET", body=None: soak.request_json(base, f"/api/v1/{path}", token, method, body)
    finally:
        if not soak.stop_process(process):
            raise RuntimeError("server did not shut down gracefully")


def modes(rows):
    return {axis["axis"]: axis["interpolation"] for axis in rows if axis["axis"] in PICKS}


def run(server, dotnet, report):
    report["serverSha256"] = soak.sha256_file(server)
    with tempfile.TemporaryDirectory(prefix="mfp-interpolation-settings-") as tmp:
        root = Path(tmp)
        fresh, upgraded = root / "fresh", root / "upgraded"
        fresh.mkdir()
        (upgraded / "config").mkdir(parents=True)
        file = upgraded / "config/device-axis-settings.json"
        file.write_text(json.dumps({"schemaVersion": 1, "axes": [{"axis": "L0", "minimum": 0, "maximum": 1,
                        "inverted": False, "interpolation": "Linear", "limitEnabled": False,
                        "limitMinimum": 0, "limitMaximum": 1}]}), encoding="utf-8")
        with host(server, dotnet, fresh) as api:
            report["cleanInstall"] = modes(api("device-axes"))
            if report["cleanInstall"] != dict.fromkeys(PICKS, "Pchip"):
                raise ValueError("fresh defaults were not Pchip")
        with host(server, dotnet, upgraded) as api:
            report["loadedSchema1"] = modes(api("device-axes"))
            if report["loadedSchema1"] != dict.fromkeys(PICKS, "Pchip") | {"L0": "Linear"}:
                raise ValueError("schema 1 Linear was not preserved")
            for axis, interpolation in PICKS.items():
                response = api(f"device-axes/{axis}", "PUT", {
                    "minimum": 0, "maximum": 1, "interpolation": interpolation,
                })
                if response["interpolation"] != interpolation:
                    raise ValueError("API did not return requested interpolation")
            if modes(api("device-axes")) != PICKS:
                raise ValueError("settings readback did not contain four requested modes")
        persisted = json.loads(file.read_text(encoding="utf-8"))
        if persisted["schemaVersion"] != 3 or modes(persisted["axes"]) != PICKS:
            raise ValueError("persisted schema or interpolation mismatch")
        report["savedSchema"] = persisted["schemaVersion"]
        with host(server, dotnet, upgraded) as api:
            report["afterRestart"] = modes(api("device-axes"))
            if report["afterRestart"] != PICKS:
                raise ValueError("interpolation choices did not survive a process restart")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    result = {"scope": "native-linux-isolated-axis-configuration", "result": "pass"}
    try:
        run(args.server.resolve(strict=True), args.dotnet, result)
    except (ValueError, OSError, KeyError, RuntimeError) as error:
        result.update(result="fail", error=str(error))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(f"{result['result']}: {args.output}")
    return 0 if result["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
