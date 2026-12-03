#!/usr/bin/env python3
"""Drive an isolated published Linux server over HTTP and audit polled TCP lines."""
import argparse
from contextlib import ExitStack
import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time

SPEC = importlib.util.spec_from_file_location("wire", Path(__file__).with_name("check-slow-tcp-route.py"))
wire = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(wire)
soak = wire.soak


def run(args, report):
    server = args.server.resolve(strict=True)
    report["assemblySha256"] = {p.name: soak.sha256_file(p) for p in sorted(server.parent.glob("MultiFunPlayer.*.dll"))}
    report["harnessSha256"] = {Path(p).name: soak.sha256_file(Path(p)) for p in (__file__, wire.__file__, soak.__file__)}
    base = f"http://127.0.0.1:{soak.free_port()}"
    token = secrets.token_urlsafe(24)
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="mfp-polled-route-")))
        env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_", "ASPNETCORE_"))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100", MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{k.upper()}_ROOT": str(root / k) for k in ("config", "keys", "logs", "scripts")})
        if args.fnos_profile:
            env.update(MFP_PLATFORM="fnos", MFP_FNOS_SYSTEM_VERSION="profile-test")
        command = [args.dotnet, str(server)]
        if args.native_apphost:
            apphost = server.with_name("MultiFunPlayer.Server")
            report["apphostSha256"] = soak.sha256_file(apphost)
            command = [str(apphost)]
        log = stack.enter_context(args.output.with_suffix(".server.log").open("wb"))
        proc = subprocess.Popen(command, cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

        def stop():
            report['gracefulShutdown'] = soak.stop_process(proc)
            if not report['gracefulShutdown']:
                raise ValueError('polled fixture did not shut down gracefully')

        stack.callback(stop)

        def api(path, method="GET", payload=None):
            return soak.request_json(base, f"/api/v1/{path}", token, method, payload)

        def fixture(points):
            return {"actions": [{"at": at, "pos": pos} for at, pos in points]}

        def route(mode, *ids, source="clock"):
            api("runtime/routes", "PUT", {"routes": [{"sourceId": source, "outputIds": [*ids, "fixed"],
                "scriptMatchMode": mode, "scriptId": "route.funscript" if mode == "manual" else None,
                "syncOnScriptResourceChanged": False}]})

        def seek(position):
            api("player/seek", "POST", {"positionSeconds": position})

        listeners = {}
        peers = {}

        def accept(id):
            peers[id] = wire.Wire(stack.enter_context(listeners[id].accept()[0]))

        def window(label, expected_a, expected_b):
            offsets = {id: len(p.raw) - len(p.tail) for id, p in peers.items()}
            wire.drain(time.monotonic() + .25, *peers.values())
            lines = {id: p.raw[offsets[id]:len(p.raw) - len(p.tail)].decode("ascii").splitlines()
                     for id, p in peers.items()}
            report["windows"][label] = lines
            for id, expected in (("a", expected_a), ("b", expected_b)):
                if lines[id] != expected or peers[id].tail:
                    raise ValueError(f"{label}: {id} expected {expected}, received {lines[id]}")

        soak.wait_for_live(base, 15)
        if api("settings")["fnosScriptAccess"]["available"] is not args.fnos_profile:
            raise ValueError("unexpected platform flag")
        for id in ("clock", "replacement"):
            api("media-sources", "POST", {"id": id, "name": id, "kind": "internal", "endpoint": ""})
        api("scripts", "POST", {"id": "route.funscript", "content": json.dumps(fixture(
            [(1000, 20), (1500, 90), (1750, 10), (2250, 50)]))})
        api("scripts/load", "POST", {"name": "guard", "axis": "L0", "content": fixture([(0, 5), (4000, 5)])})
        for id, lo, hi in (("a", .2, .8), ("b", 0, 1), ("fixed", 0, 1)):
            listener = listeners[id] = stack.enter_context(socket.socket())
            listener.bind(("127.0.0.1", 0))
            listener.listen(2)
            listener.settimeout(5)
            mode = "FixedUpdate" if id == "fixed" else "PolledUpdate"
            result = api("output-targets", "POST", {"id": id, "name": id, "protocol": "tcp",
                "endpoint": f"127.0.0.1:{listener.getsockname()[1]}", "updateType": mode,
                "offloadElapsedTime": id == "fixed", "tcodeOutputPrecision": 4,
                "tcodeAxes": {"L0": {"minimum": lo, "maximum": hi}}})
            if result["updateType"] != mode or not result["connected"]:
                raise ValueError(f"{id}: unexpected create readback {result}")
            accept(id)
        window("unbound", [], [])
        route("global", "a", "b")
        seek(.99)
        window("global", [], [])
        route("manual", "a", "b")
        window("missing-first-duration", [], [])
        seek(1.01)
        window("first-segment", ["L07399I500"], ["L08999I500"])
        if api("device-axes/pose", "POST", {"targetId": "a", "axes": {"L0": .7}})["sent"] != 0:
            raise ValueError("manual pose reported a polled delivery")
        api("output-targets/a/disconnect", "POST", {})
        peers.pop("a").sock.close()
        api("output-targets/a/connect", "POST", {})
        accept("a")
        seek(1.1)
        window("reconnect-no-history", [], [])
        seek(1.51)
        window("next-segment", ["L02600I250"], ["L01000I250"])
        route("manual", "b", source="replacement")
        window("reassign-boundary", [], ["L01000I250"])
        seek(1.76)
        window("removed-and-new-owner", [], ["L05000I500"])
        diagnostics = report["diagnostics"] = {item["id"]: item for item in api("output-targets")}
        if [(diagnostics[x]["sentFrames"], diagnostics[x]["reconnects"], diagnostics[x]["failedFrames"])
                for x in ("a", "b")] != [(2, 1, 0), (4, 0, 0)]:
            raise ValueError("unexpected polled target counters")
        # The parallel fixed target is not a substitute for a polled event;
        # preserve its exact complete wire bytes to audit that distinction.
        fixed_wire = peers['fixed']
        fixed_path = args.output.with_suffix('.fixed.tcode')
        fixed_path.write_bytes(fixed_wire.raw[:len(fixed_wire.raw) - len(fixed_wire.tail)])
        report['fixedWireSha256'] = soak.sha256_file(fixed_path)
        fixed = fixed_path.read_bytes().splitlines()
        if not fixed or any(b"I" in line for line in fixed):
            raise ValueError("fixed route did not send untimed frames")
        report["fixedWireFrames"] = len(fixed)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--server", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--native-apphost", action="store_true", help="Run the package apphost adjacent to --server")
    parser.add_argument("--fnos-profile", action="store_true", help="Set fnOS flags on Linux; not a NAS test")
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"result": "fail", "profile": "fnos-flag-on-linux" if args.fnos_profile else "linux", "windows": {}}
    try:
        run(args, report)
        report["result"] = "pass"
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        report["error"] = str(error)
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(f"{report['result']}: {args.output}")
    return int(report["result"] != "pass")


if __name__ == "__main__":
    raise SystemExit(main())
