#!/usr/bin/env python3
"""Measure D10 target-specific axis ranges and isolation on real Linux TCP sockets."""
import argparse
from contextlib import ExitStack
from decimal import Decimal, ROUND_HALF_UP
import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time

SPEC = importlib.util.spec_from_file_location("axes_fixture", Path(__file__).with_name("check-script-axis-assembly.py"))
axes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(axes)
soak = axes.soak


def ticks(value):
    return int((Decimal(value) * 9999).quantize(Decimal(1), rounding=ROUND_HALF_UP))


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def run(server, dotnet, output, fnos, report):
    label = "fnos-flag" if fnos else "linux"
    token = secrets.token_urlsafe(24)
    base = f"http://127.0.0.1:{soak.free_port()}"
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix=f"mfp-d10-{label}-")))
        listeners = []
        for _ in range(2):
            listener = stack.enter_context(socket.socket())
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            listener.settimeout(5)
            listeners.append(listener)
        env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_", "ASPNETCORE_"))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100", MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{name.upper()}_ROOT": str(root / name) for name in ("scripts", "config", "logs", "keys")})
        if fnos:
            env.update(MFP_PLATFORM="fnos", MFP_FNOS_SYSTEM_VERSION="profile-test")
        with output.with_suffix(f".{label}.server.log").open("wb") as sink:
            proc = subprocess.Popen([dotnet, str(server)], cwd=server.parent, env=env, stdout=sink, stderr=subprocess.STDOUT)

        def api(path, method="GET", body=None):
            return soak.request_json(base, "/api/v1/" + path, token, method, body)

        def drain(duration, *wires):
            axes.wire_tool.drain(time.monotonic() + duration, *wires)

        try:
            soak.wait_for_live(base, 15)
            require(api("settings")["fnosScriptAccess"]["available"] is fnos, "platform flag did not reach server")
            api("device-axes/L0", "PUT", {"minimum": .1, "maximum": .9, "inverted": True, "interpolation": "Linear",
                "limitEnabled": True, "limitMinimum": .2, "limitMaximum": .6})
            api("device-axes/R0", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear"})
            script_id = "dual-target.funscript"
            fixture = {"actions": axes.actions(30), "axes": [{"id": "R0", "actions": axes.actions(67)}]}
            api("scripts", "POST", {"id": script_id, "content": json.dumps(fixture)})
            api("scripts/load", "POST", {"name": "guard.funscript", "axis": "L0", "content": {"actions": axes.actions(95)}})
            api("media-sources", "POST", {"id": "clock", "name": "Internal", "kind": "internal", "endpoint": ""})
            policies = [{"L0": {"minimum": .2, "maximum": .5}, "R0": {"enabled": False}},
                        {"L0": {"minimum": .05, "maximum": .75}}]
            targets = [{"id": name, "name": name, "protocol": "tcp", "updateRateHz": 100,
                        "endpoint": f"127.0.0.1:{listener.getsockname()[1]}", "tcodeOutputPrecision": 4, "tcodeAxes": policy}
                       for name, listener, policy in zip(("target-a", "target-b"), listeners, policies, strict=True)]
            for target in targets:
                require(api("output-targets", "POST", target)["connected"], "target failed to connect")
            route = {"sourceId": "clock", "outputIds": ["target-a", "target-b"], "scriptId": script_id,
                     "scriptMatchMode": "manual", "loopEnabled": False}
            api("runtime/routes", "PUT", {"routes": [route]})
            soak.check_route(base, token, route)
            a, b = [axes.AxisWire(stack.enter_context(listener.accept()[0])) for listener in listeners]
            api("player/play", "POST", {})
            # Distinct target maps are computed independently of the implementation. For L0, raw .30
            # -> inverted .70 -> globally clipped .60 -> globally calibrated .58 -> one per-target map.
            calibrated = Decimal(".1") + Decimal(".8") * Decimal(".6")
            guard_calibrated = Decimal(".1") + Decimal(".8") * Decimal(".2")
            require(calibrated != guard_calibrated, "global guard aliases the routed script after calibration")
            report["calibratedRouteL0"] = str(calibrated)
            report["calibratedGlobalGuardL0"] = str(guard_calibrated)
            expected_a = {"L0": ticks(Decimal(".2") + Decimal(".3") * calibrated)}
            expected_b = {"L0": ticks(Decimal(".05") + Decimal(".70") * calibrated), "R0": ticks(".67")}
            expected_new_a = {"L0": ticks(Decimal(".4") + Decimal(".4") * calibrated), "R0": ticks(".167")}
            drain(4.6, a, b)

            def sample(name, windows):
                offsets = [len(wire.records) for wire, _ in windows]
                drain(.30, *(wire for wire, _ in windows))
                result = [{"expected": expected, "frames": wire.records[offset:]}
                          for offset, (wire, expected) in zip(offsets, windows, strict=True)]
                report["cases"][name] = result
                require(all(len(row["frames"]) >= 22 and all(frame == row["expected"] for frame in row["frames"])
                            for row in result), f"{label} {name}: missing or wrong axes")

            sample("independent-ranges-and-suppression", [(a, expected_a), (b, expected_b)])
            bad = targets[0] | {"tcodeAxes": {"L0": {"minimum": .9, "maximum": .1}}}
            try:
                api("output-targets/target-a", "PUT", bad)
            except RuntimeError as error:
                require("HTTP 400:" in str(error) or "HTTP 422:" in str(error), f"unexpected rejection: {error}")
            else:
                raise RuntimeError("invalid target range accepted")
            sample("invalid-edit-keeps-both-live", [(a, expected_a), (b, expected_b)])
            update = targets[0] | {"tcodeAxes": {"L0": {"minimum": .4, "maximum": .8}, "R0": {"enabled": True, "minimum": .1, "maximum": .2}}}
            begin = len(b.records)
            require(api("output-targets/target-a", "PUT", update)["connected"], "edited target did not reconnect")
            next_a = axes.AxisWire(stack.enter_context(listeners[0].accept()[0]))
            soak.check_route(base, token, route)
            drain(.08, next_a, b)
            sample("edit-a-leaves-original-b-connection", [(next_a, expected_new_a), (b, expected_b)])
            uninterrupted_b = b.records[begin:]
            report["bOriginalConnectionAfterEdit"] = len(uninterrupted_b)
            require(len(uninterrupted_b) >= 24 and all(frame == expected_b for frame in uninterrupted_b),
                    "unedited target changed or stopped on its original TCP connection")
        finally:
            report["gracefulShutdown"] = soak.stop_process(proc)
            require(report["gracefulShutdown"], "test process did not stop cleanly")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    server = args.server.resolve(strict=True)
    report = {"result": "pass", "scope": "D10 native Linux TCP and fnOS flag on Linux, no hardware or real fnOS",
              "assemblySha256": {dll.name: soak.sha256_file(dll) for dll in server.parent.glob("MultiFunPlayer.*.dll")},
              "harnessSha256": {Path(source).name: soak.sha256_file(Path(source))
                                for source in (__file__, axes.__file__, axes.wire_tool.__file__, soak.__file__)},
              "profiles": {}}
    for name, flag in (("linux", False), ("fnosFlag", True)):
        profile = report["profiles"][name] = {"result": "pass", "cases": {}}
        try:
            run(server, args.dotnet, args.output, flag, profile)
        except (OSError, RuntimeError, ValueError, KeyError) as error:
            profile.update(result="fail", error=str(error))
            report["result"] = "fail"
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
