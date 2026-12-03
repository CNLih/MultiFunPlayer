#!/usr/bin/env python3
"""Compare actual TCode with and without the fnOS flag on the same Linux build.

This is a deployment-switch isolation check, not a real fnOS target test.
"""

import argparse
from decimal import Decimal, ROUND_HALF_UP
import hashlib
import importlib.util
import json
import os
import re
import secrets
import socket
import subprocess
import tempfile
from pathlib import Path

HELPERS = importlib.util.spec_from_file_location("portable_soak", Path(__file__).with_name("run-portable-soak.py"))
soak = importlib.util.module_from_spec(HELPERS)
HELPERS.loader.exec_module(soak)

FIXTURE = {"actions": [{"at": 0, "pos": 0}, {"at": 1000, "pos": 100}]}
SAMPLE_TIMES_MS = (0, 350, 700, 950)


def expected_commands(precision):
    # Linear 0–1 script mapped into the target's explicit [0.25, 0.75].
    # The fixture stays away from decimal midpoints and has four distinct
    # outputs even with a one-digit target (the old fixture did not).
    digits = 4 if precision is None else precision
    result = []
    for time_ms in SAMPLE_TIMES_MS:
        value = Decimal("0.25") + Decimal("0.5") * Decimal(time_ms) / 1000
        scaled = int((value * (10**digits - 1)).quantize(Decimal(1), rounding=ROUND_HALF_UP))
        result.append(f"L0{scaled:0{digits}d}I10")
    return result


def profile(server, dotnet, fnos, precision=None):
    token = secrets.token_urlsafe(24)
    url = f"http://127.0.0.1:{soak.free_port()}"
    with tempfile.TemporaryDirectory(prefix="mfp-platform-profile-") as temp, socket.socket() as listener:
        root = Path(temp)
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        listener.settimeout(5)
        env = {key: value for key, value in os.environ.items() if not key.startswith(("MFP_", "TRIM_"))}
        env.update(ASPNETCORE_URLS=url, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100")
        env.update({f"MFP_{name.upper()}_ROOT": str(root / name) for name in ("config", "keys", "scripts", "logs")})
        if fnos:
            env.update(MFP_PLATFORM="fnos", MFP_FNOS_SYSTEM_VERSION="profile-test")
        log = root / "server.log"
        with log.open("wb") as sink:
            process = subprocess.Popen([dotnet, str(server)], cwd=server.parent, env=env, stdout=sink, stderr=subprocess.STDOUT)
        try:
            soak.wait_for_live(url, 12)

            def api(path, method="GET", payload=None):
                return soak.request_json(url, "/api/v1/" + path, token, method, payload)

            available = api("settings")["fnosScriptAccess"]["available"]
            if available is not fnos:
                raise RuntimeError("settings did not distinguish the two platform profiles")
            axes = api("device-axes")
            api("device-axes/L0", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear", "autoHomeEnabled": False})
            request = {"id": "profile", "name": "Isolated profile probe", "protocol": "tcp",
                       "endpoint": f"127.0.0.1:{listener.getsockname()[1]}", "updateRateHz": 100,
                       "tcodeAxes": {"L0": {"minimum": .25, "maximum": .75}}}
            if precision is not None:
                request["tcodeOutputPrecision"] = precision
            target = api("output-targets", "POST", request)
            if target.get("tcodeOutputPrecision") != precision or api("output-targets")[0].get("tcodeOutputPrecision") != precision:
                raise RuntimeError("target did not preserve the requested precision in API readback")
            position_digits = precision if precision is not None else 4
            wire_shape = rb"L0[0-9]{%d}I10\n" % position_digits
            if not target["connected"]:
                raise RuntimeError("loopback target failed to connect")
            with listener.accept()[0] as receiver, receiver.makefile("rb") as wire:
                receiver.settimeout(5)

                def record():
                    command = wire.readline(512)
                    if not re.fullmatch(wire_shape, command):
                        raise RuntimeError(f"unexpected command: {command!r}")
                    return command.decode("ascii").rstrip("\n")

                api("scripts/load", "POST", {"name": "profile.funscript", "axis": "L0", "content": FIXTURE})
                frames = [record()]
                for position_ms in SAMPLE_TIMES_MS[1:]:
                    api("player/seek", "POST", {"positionSeconds": position_ms / 1000})
                    frames.append(record())
                result = {"fnosAccessAvailable": available, "axes": axes, "commands": frames}
        finally:
            stopped = soak.stop_process(process)
        if not stopped:
            raise RuntimeError("test server did not stop normally")
        return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--precision", type=int, choices=range(1, 9), help="explicit per-target position digits")
    args = parser.parse_args()
    try:
        server = args.server.resolve(strict=True)
        linux, simulated_fnos = (profile(server, args.dotnet, fnos, args.precision) for fnos in (False, True))
        expected = expected_commands(args.precision)
        equal = (linux["commands"] == simulated_fnos["commands"] == expected
                 and linux["axes"] == simulated_fnos["axes"])
        report = {"status": "pass" if equal else "fail", "scope": "same Linux build and host; fnOS flag simulation only",
                  "serverSha256": hashlib.sha256(server.read_bytes()).hexdigest(),
                  "productAssemblySha256": {dll.name: soak.sha256_file(dll)
                                            for dll in sorted(server.parent.glob("MultiFunPlayer.*.dll"))},
                  "requestedPrecision": args.precision, "expectedCommands": expected,
                  "linux": {key: value for key, value in linux.items() if key != "axes"},
                  "fnosFlag": {key: value for key, value in simulated_fnos.items() if key != "axes"},
                  "effectiveAxesMatch": linux["axes"] == simulated_fnos["axes"]}
    except (OSError, RuntimeError, TypeError, KeyError) as error:
        report = {"status": "fail", "reason": str(error)}
    print(json.dumps(report, indent=2))
    return 0 if report["status"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
