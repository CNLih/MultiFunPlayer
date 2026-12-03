#!/usr/bin/env python3
"""Verify fixed D11 options on a real Linux TCode TCP route or inspect historical gaps."""
import argparse
from contextlib import ExitStack
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import socket
import subprocess
import tempfile
import time

SPEC = importlib.util.spec_from_file_location("wire", Path(__file__).with_name("check-slow-tcp-route.py"))
wire_tool = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(wire_tool)
soak = wire_tool.soak
FIELD = re.compile(rb"L0(\d{4})(?:I([1-9]\d*))?")
OPTIONS = {
    "dirty": {"updateType": "FixedUpdate", "sendDirtyValuesOnly": True},
    "offload": {"updateType": "FixedUpdate", "offloadElapsedTime": True},
    "polled": {"updateType": "PolledUpdate"},
}


def run(args, report):
    server = args.server.resolve(strict=True)
    report["assemblySha256"] = {dll.name: soak.sha256_file(dll) for dll in server.parent.glob("MultiFunPlayer.*.dll")}
    report["harnessSha256"] = {Path(source).name: soak.sha256_file(Path(source))
                               for source in (__file__, wire_tool.__file__, soak.__file__)}
    base = f"http://127.0.0.1:{soak.free_port()}"
    token = secrets.token_urlsafe(24)
    selected = {name: option for name, option in OPTIONS.items() if not args.fixed_only or name != "polled"}
    if args.fixed_only:
        report["cases"]["polled"] = {"result": "separate-check", "verifier": "tools/check-polled-tcp-route.py"}
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="mfp-tcode-modes-")))
        listeners = {}
        for name in selected:
            listener = listeners[name] = stack.enter_context(socket.socket())
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            listener.settimeout(5)
        env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_", "ASPNETCORE_"))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100", MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{key.upper()}_ROOT": str(root / key) for key in ("config", "keys", "logs", "scripts")})
        if args.fnos_profile:
            env.update(MFP_PLATFORM="fnos", MFP_FNOS_SYSTEM_VERSION="profile-test")
        with args.output.with_suffix(".server.log").open("wb") as sink:
            proc = subprocess.Popen([args.dotnet, str(server)], cwd=server.parent, env=env, stdout=sink, stderr=subprocess.STDOUT)

        def api(path, method="GET", payload=None):
            return soak.request_json(base, f"/api/v1/{path}", token, method, payload)

        try:
            soak.wait_for_live(base, 15)
            if api("settings")["fnosScriptAccess"]["available"] is not args.fnos_profile:
                raise RuntimeError("unexpected platform profile")
            api("device-axes/L0", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear"})
            api("media-sources", "POST", {"id": "clock", "name": "Internal", "kind": "internal", "endpoint": ""})
            wires = {}
            for target, legacy_shape in selected.items():
                definition = {"id": target, "name": target, "protocol": "tcp", "updateRateHz": 100,
                              "endpoint": f"127.0.0.1:{listeners[target].getsockname()[1]}"} | legacy_shape
                try:
                    saved = api("output-targets", "POST", definition)
                except RuntimeError as error:
                    if not (args.fixed_implemented and target == "polled" and "HTTP 400:" in str(error) and "not implemented" in str(error)):
                        raise
                    report["cases"][target] = {"result": "unsupported", "structuredRejection": str(error)}
                    continue
                if args.fixed_implemented and target == "polled":
                    raise RuntimeError("unsupported polled mode was silently accepted")
                if not saved["connected"]:
                    raise RuntimeError(f"{target} socket did not connect")
                report["cases"][target] = {"submittedLegacyOptions": legacy_shape,
                    "optionReadback": {key: saved.get(key) for key in legacy_shape}}
                if args.fixed_implemented and any(saved.get(key) != value for key, value in legacy_shape.items()):
                    raise RuntimeError(f"{target} did not preserve its options")
                wires[target] = wire_tool.Wire(stack.enter_context(listeners[target].accept()[0]))

            def fixture(value):
                return {"actions": [{"at": 0, "pos": value}, {"at": 60000, "pos": value}]}

            for script, position in (("plateau-a.funscript", 27), ("plateau-b.funscript", 73)):
                api("scripts", "POST", {"id": script, "content": json.dumps(fixture(position))})
            api("scripts/load", "POST", {"name": "guard.funscript", "axis": "L0", "content": fixture(5)})

            def bind(script):
                route = {"sourceId": "clock", "outputIds": sorted(wires), "scriptId": script, "scriptMatchMode": "manual",
                         "loopEnabled": False, "syncOnScriptResourceChanged": False}
                api("runtime/routes", "PUT", {"routes": [route]})
                soak.check_route(base, token, route)

            def drain(seconds):
                wire_tool.drain(time.monotonic() + seconds, *wires.values())

            def window(expected):
                # Slice the captured stream at line boundaries, including any partial left from setup.
                offsets = {key: (len(wire.raw) - len(wire.tail)) for key, wire in wires.items()}
                drain(.6)
                for key, wire in wires.items():
                    lines = wire.raw[offsets[key]:len(wire.raw) - len(wire.tail)].splitlines()
                    matches = [FIELD.fullmatch(line) for line in lines]
                    if args.fixed_implemented and key == "dirty":
                        if lines:
                            raise RuntimeError(f"dirty unchanged plateau was not silent: {lines[:4]}")
                    elif len(matches) < 30 or not all(m is not None and int(m[1]) == expected for m in matches):
                        raise RuntimeError(f"{key} did not receive the routed plateau: {lines[:4]}")
                    if args.fixed_implemented and key == "offload" and any(m[2] is not None for m in matches):
                        raise RuntimeError(f"offload still included an I field: {lines[:4]}")
                    case = report["cases"][key]
                    case.setdefault("plateaus", []).append({"durationSeconds": .6, "positionTCode": expected,
                        "wireFrames": len(matches), "withTimeField": sum(m[2] is not None for m in matches),
                        "wireLines": [line.decode("ascii") for line in lines]})

            bind("plateau-a.funscript")
            api("player/play", "POST", {})
            drain(4.6)
            window(2700)
            dirty = wires["dirty"]
            offset = len(dirty.raw) - len(dirty.tail)
            bind("plateau-b.funscript")
            drain(.3)
            if args.fixed_implemented:
                changed = dirty.raw[offset:len(dirty.raw) - len(dirty.tail)].splitlines()
                if len(changed) != 1 or not re.fullmatch(rb"L07299I[1-9]\d*", changed[0]):
                    raise RuntimeError(f"dirty switch did not send one updated axis: {changed[:4]}")
                report["cases"]["dirty"]["scriptChange"] = changed[0].decode("ascii")
            window(7299)
            if args.fixed_implemented:
                offset = len(dirty.raw) - len(dirty.tail)
                api("player/seek", "POST", {"positionSeconds": 2})
                drain(.3)
                changed = dirty.raw[offset:len(dirty.raw) - len(dirty.tail)].splitlines()
                if len(changed) != 1 or not re.fullmatch(rb"L07299I[1-9]\d*", changed[0]):
                    raise RuntimeError(f"unchanged seek did not reseed the axis: {changed[:4]}")
                report["cases"]["dirty"]["sameValueSeek"] = changed[0].decode("ascii")
            if args.repeat_switches:
                # The previous seek still owns a four-second sync even at the
                # same value. Test script-switch policy after that independent
                # transition ends; disabling a new switch sync must not cancel it.
                drain(4.6)
                offload = wires["offload"]

                def boundary(wire):
                    return len(wire.raw) - len(wire.tail)

                def slice_lines(wire, offset):
                    return wire.raw[offset:boundary(wire)].splitlines()

                report["repeatSwitches"] = []
                for i in range(args.repeat_switches):
                    side, expected, previous = ("a", 2700, 7299) if i % 2 == 0 else ("b", 7299, 2700)
                    dirty_offset, offload_offset = boundary(dirty), boundary(offload)
                    bind(f"plateau-{side}.funscript")
                    drain(.25)
                    first = slice_lines(dirty, dirty_offset)
                    second = slice_lines(offload, offload_offset)
                    target = f"L0{expected:04}".encode()
                    source = f"L0{previous:04}".encode()
                    first_target = next((index for index, line in enumerate(second) if line == target), len(second))
                    report["repeatSwitches"].append({"cycle": i + 1, "positionTCode": expected,
                        "dirtyLines": [line.decode("ascii") for line in first],
                        "offloadLines": [line.decode("ascii") for line in second]})
                    if len(first) != 1 or not re.fullmatch(target + rb"I[1-9]\d*", first[0]):
                        raise RuntimeError(f"cycle {i + 1}: dirty route did not send exactly one target frame")
                    if (len(second) - first_target < 15 or any(line != source for line in second[:first_target])
                            or any(line != target for line in second[first_target:])):
                        raise RuntimeError(f"cycle {i + 1}: no continuous, untimed post-switch response")
            counter_fields = ("failedFrames", "coalescedFrames", "supersededFrames", "reconnects")
            report["targetCounters"] = {target["id"]: {field: target[field] for field in counter_fields}
                                        for target in api("output-targets")}
            if any(any(counters.values()) for counters in report["targetCounters"].values()):
                raise RuntimeError("unexpected target fault or coalescing")
            if not args.fixed_implemented:
                report["findings"] = {
                    "dirty": "The requested option was not reflected; unchanged positions continued to be emitted in the steady windows.",
                    "offload": "The requested option was not reflected; elapsed time was still emitted.",
                    "polled": "No polled mode was reflected; the connection continued the fixed stream. This is not a keyframe-event parity test.",
                }
        finally:
            report["gracefulShutdown"] = soak.stop_process(proc)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    variant = parser.add_mutually_exclusive_group()
    variant.add_argument("--fixed-implemented", action="store_true",
                         help="require fixed options; verify historical builds explicitly reject PolledUpdate")
    variant.add_argument("--fixed-only", action="store_true",
                         help="test fixed options only; use check-polled-tcp-route.py for modern separate polled output")
    parser.add_argument("--fnos-profile", action="store_true")
    parser.add_argument("--repeat-switches", type=int, default=0, help="stress the fixed options with N alternating script bindings")
    args = parser.parse_args()
    args.fixed_implemented |= args.fixed_only
    if not 0 <= args.repeat_switches <= 100 or (args.repeat_switches and not args.fixed_implemented):
        parser.error("--repeat-switches accepts 0 through 100 and requires --fixed-implemented or --fixed-only")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    result = {"result": "error", "scope": "legacy-shaped capability probe with frozen Linux routes; no WPF runtime or hardware", "cases": {}, "fnosProfile": args.fnos_profile}
    try:
        run(args, result)
        if not result["gracefulShutdown"]:
            raise ValueError("server did not stop gracefully")
        if args.fixed_implemented:
            result["result"] = "pass"
        else:
            if any(value is not None for case in result["cases"].values() for value in case["optionReadback"].values()):
                raise ValueError("observed capabilities changed; use --fixed-implemented")
            if any(p["withTimeField"] != p["wireFrames"] for p in result["cases"]["offload"]["plateaus"]):
                raise ValueError("offload behavior changed; inspect wire records")
            result["result"] = "fail"
    except (OSError, RuntimeError, ValueError, KeyError) as error:
        result["error"] = str(error)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(f"{result['result']}: {args.output}")
    return {"pass": 0, "fail": 1, "error": 2}[result["result"]]


if __name__ == "__main__":
    raise SystemExit(main())
