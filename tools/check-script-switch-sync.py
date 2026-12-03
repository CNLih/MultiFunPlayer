#!/usr/bin/env python3
"""Verify explicit script-resource sync choices on an active Linux routed TCP connection."""
import argparse
import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time

SPEC = importlib.util.spec_from_file_location("axes", Path(__file__).with_name("check-script-axis-assembly.py"))
axes = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(axes)
soak = axes.soak


def run(server, dotnet, report, output):
    base = f"http://127.0.0.1:{soak.free_port()}"
    token = secrets.token_urlsafe(32)

    def api(path, method="GET", body=None):
        return soak.request_json(base, f"/api/v1/{path}", token, method, body)

    with tempfile.TemporaryDirectory(prefix="mfp-script-sync-") as root, socket.socket() as listener:
        env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_", "ASPNETCORE_"))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100", MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{key.upper()}_ROOT": str(Path(root) / key) for key in ("config", "keys", "scripts", "logs")})
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        listener.settimeout(5)
        with output.with_suffix(".server.log").open("wb") as log:
            process = subprocess.Popen([dotnet, str(server)], cwd=server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)
        try:
            soak.wait_for_live(base, 15)
            api("media-sources", "POST", {"id": "clock", "name": "Internal", "kind": "internal", "endpoint": ""})
            api("output-targets", "POST", {"id": "wire", "name": "TCP", "protocol": "tcp", "updateRateHz": 100,
                                         "endpoint": f"127.0.0.1:{listener.getsockname()[1]}"})
            for name, position in (("low.funscript", 20), ("high.funscript", 80)):
                api("scripts", "POST", {"id": name, "content": json.dumps({"actions": axes.actions(position)})})
            api("scripts/load", "POST", {"name": "guard.funscript", "axis": "L0", "content": {"actions": axes.actions(5)}})

            def bind(name, smooth=None):
                expected = {"sourceId": "clock", "outputIds": ["wire"], "scriptId": name,
                            "scriptMatchMode": "manual", "loopEnabled": False}
                if smooth is not None:
                    expected["syncOnScriptResourceChanged"] = smooth
                api("runtime/routes", "PUT", {"routes": [expected]})
                return soak.check_route(base, token, expected)

            bind("low.funscript")
            with listener.accept()[0] as connection:
                wire = axes.AxisWire(connection)
                api("player/play", "POST", {})

                def drain(duration):
                    axes.wire_tool.drain(time.monotonic() + duration, wire)

                drain(4.6)  # Do not mix the initial play synchronization into switch behavior.
                if len(wire.records) < 25 or any(frame != {"L0": 2000} for frame in wire.records[-20:]):
                    raise RuntimeError("did not establish the low-script steady state")

                def capture(name, smooth):
                    offset = len(wire.records)
                    readback = bind(name, smooth)
                    drain(.24)
                    frames = [frame["L0"] for frame in wire.records[offset:]]
                    report["cases"]["default" if smooth is None else "disabled"] = {"readback": readback, "values": frames}
                    if len(frames) < 15:
                        raise RuntimeError("insufficient routed frame count after changing the binding")
                    return frames

                off = capture("high.funscript", False)
                # The socket may already have a pre-switch line. After the first new line, every line must be the new value.
                first = next((i for i, value in enumerate(off) if value != 2000), len(off))
                if first > 6 or not off[first:] or any(value != 7999 for value in off[first:]):
                    raise RuntimeError(f"disabled switch unexpectedly blended: {off}")
                default = capture("low.funscript", None)
                changed = [value for value in default if value != 7999]
                if len(changed) < 12 or not all(2000 < value < 7999 for value in changed) or changed[-1] >= changed[0]:
                    raise RuntimeError(f"default switch did not smoothly blend: {default}")
        finally:
            report["gracefulShutdown"] = soak.stop_process(process)
            if not report["gracefulShutdown"]:
                raise RuntimeError("server shutdown was not graceful")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", required=True, type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    server = args.server.resolve(strict=True)
    report = {"result": "fail", "scope": "Linux real software TCP; not WPF, fnOS firmware or device motion",
              "assemblySha256": {dll.name: soak.sha256_file(dll) for dll in sorted(server.parent.glob("MultiFunPlayer.*.dll"))},
              "cases": {}}
    try:
        run(server, args.dotnet, report, args.output)
        report["result"] = "pass"
    except (OSError, RuntimeError, KeyError, ValueError) as error:
        report["error"] = str(error)
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
