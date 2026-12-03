#!/usr/bin/env python3
"""Validate persisted axis policies through routed TCP in two Linux process profiles."""
import argparse
from contextlib import contextmanager
import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time

SPEC = importlib.util.spec_from_file_location("script_axes", Path(__file__).with_name("check-script-axis-assembly.py"))
axes_tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(axes_tool)
soak = axes_tool.soak
CONTROL = {"smartLimitInputAxis": "L0", "smartLimitMode": "Value", "smartLimitTarget": .2,
           "smartLimitPoints": [{"x": 0, "y": 100}, {"x": 50, "y": 50}, {"x": 100, "y": 0}]}
AUTO_HOME = {"autoHomeEnabled": True, "autoHomeInsideScript": True, "autoHomeDelay": .1,
             "autoHomeDuration": .2, "autoHomeTarget": .25}
AXIS = {"minimum": 0, "maximum": 1, "interpolation": "Linear"}


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def run_profile(server, dotnet, report_path, fnos, auto_home=False):
    label = "fnos-flag" if fnos else "linux"
    control = AUTO_HOME if auto_home else CONTROL
    token = secrets.token_urlsafe(24)
    base = f"http://127.0.0.1:{soak.free_port()}"
    report = {"fnosMarker": fnos, "cases": {}, "settleSeconds": 4.6}

    def api(path, method="GET", payload=None):
        return soak.request_json(base, f"/api/v1/{path}", token, method, payload)

    with tempfile.TemporaryDirectory(prefix=f"mfp-smart-{label}-") as temp:
        env = {key: value for key, value in os.environ.items() if not key.startswith(("MFP_", "TRIM_", "ASPNETCORE_"))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100", MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{name.upper()}_ROOT": str(Path(temp) / name) for name in ("config", "keys", "scripts", "logs")})
        if fnos:
            env.update(MFP_PLATFORM="fnos", MFP_FNOS_SYSTEM_VERSION="profile-test")

        @contextmanager
        def start(phase):
            log = report_path.with_suffix(f".{label}-{phase}.log")
            with log.open("wb") as stream:
                process = subprocess.Popen([dotnet, str(server)], cwd=server.parent, env=env,
                                           stdout=stream, stderr=subprocess.STDOUT)
            try:
                soak.wait_for_live(base, 15)
                marker = api("settings")["fnosScriptAccess"]["available"]
                require(marker is fnos, "requested platform flag did not match the deployment API")
                yield
            finally:
                require(soak.stop_process(process), f"{label} {phase} process did not stop gracefully")

        fixture = {"actions": axes_tool.actions(50), "axes": [{"id": "R0", "actions": axes_tool.actions(80)}]}
        script_id = "smart-limit-route.funscript"
        with start("configure"):
            api("device-axes/L0", "PUT", AXIS | {"minimum": .1, "maximum": .3})
            api("device-axes/R0", "PUT", AXIS | control)
            require(api("scripts", "POST", {"id": script_id, "content": json.dumps(fixture)})["id"] == script_id,
                    "fixture upload changed its identifier")

        with start("restarted"), socket.socket() as listener:
            axis = next(axis for axis in api("device-axes") if axis["axis"] == "R0")
            report["persistedControl"] = {key: axis.get(key) for key in control}
            require(report["persistedControl"] == control, f"{label}: restart lost the custom rule")
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            listener.settimeout(5)
            source = api("media-sources", "POST", {"id": "smart-clock", "name": "Isolated clock", "kind": "internal", "endpoint": ""})
            target = api("output-targets", "POST", {"id": "smart-wire", "name": "Isolated wire", "protocol": "tcp",
                         "endpoint": f"127.0.0.1:{listener.getsockname()[1]}", "updateRateHz": 100})
            require(source["connected"] and target["connected"], "source or target failed to connect")
            route = {"sourceId": source["id"], "outputIds": [target["id"]], "scriptId": script_id,
                     "scriptMatchMode": "manual", "loopEnabled": False}
            api("runtime/routes", "PUT", {"routes": [route]})
            soak.check_route(base, token, route)
            api("scripts/load", "POST", {"name": "guard.funscript", "axis": "L0", "content": {"actions": axes_tool.actions(5)}})
            with listener.accept()[0] as receiver:
                wire = axes_tool.AxisWire(receiver)
                api("player/play", "POST", {})

                def drain(duration):
                    axes_tool.wire_tool.drain(time.monotonic() + duration, wire)

                def sample(name, expected):
                    # Runtime routes preserve the four-second desktop startup sync.
                    drain(report["settleSeconds"])
                    offset = len(wire.records)
                    drain(.27)
                    frames = wire.records[offset:]
                    report["cases"][name] = {"expected": expected, "wire": frames}
                    require(len(frames) >= 20 and all(frame == expected for frame in frames),
                            f"{label}: unexpected {name} TCP frames: {frames[:4]}")

                if auto_home:
                    sample("auto-home-inside-persisted", {"L0": 2000, "R0": 2500})
                    toggle = {"autoHomeInsideScript": False}
                    second_name = "inside-disabled-retains-running-script"
                else:
                    # Dependency is raw L0=.50, not its calibrated .20.
                    sample("custom-persisted", {"L0": 2000, "R0": 5000})
                    toggle = {"smartLimitPoints": []}
                    second_name = "explicit-empty-disables-limit"
                api("runtime/routes", "PUT", {"routes": []})
                drain(.1)
                changed = api("device-axes/R0", "PUT", AXIS | toggle)
                require(all(changed.get(key) == value for key, value in (control | toggle).items()),
                        f"{label}: changing one option lost the rest of the rule")
                api("runtime/routes", "PUT", {"routes": [route]})
                soak.check_route(base, token, route)
                sample(second_name, {"L0": 2000, "R0": 7999})
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--auto-home", action="store_true", help="exercise D06 auto-home inside a script instead of smart limits")
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    server = args.server.resolve(strict=True)
    report = {"result": "fail", "scope": "Linux native vs fnOS flag on the same Linux host; none on real fnOS",
              "assemblySha256": {dll.name: soak.sha256_file(dll) for dll in sorted(server.parent.glob("MultiFunPlayer.*.dll"))},
              "policy": "auto-home" if args.auto_home else "smart-limit", "profiles": {}}
    for label, marker in (("linux", False), ("fnosFlag", True)):
        try:
            report["profiles"][label] = run_profile(server, args.dotnet, args.output, marker, args.auto_home)
        except (RuntimeError, ValueError, OSError, KeyError, StopIteration) as error:
            report["profiles"][label] = {"error": str(error)}
    if all("cases" in profile for profile in report["profiles"].values()):
        report["result"] = "pass"
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
