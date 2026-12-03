#!/usr/bin/env python3
"""Check D15 UDP and WebSocket output from a frozen server using Linux software peers."""
import argparse
from contextlib import ExitStack
import importlib.util
import json
import os
from pathlib import Path
import re
import secrets
import select
import socket
import statistics
import subprocess
import tempfile
import time

SPEC = importlib.util.spec_from_file_location("portable_soak", Path(__file__).with_name("run-portable-soak.py"))
soak = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(soak)
PROBE = Path(__file__).with_name("TCodeWebSocketProbe")
FRAME = re.compile(r"L03400I([1-9][0-9]{0,2}) R06899I\1")


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


def run(args, report):
    server = args.server.resolve(strict=True)
    dotnet = args.dotnet
    report["assemblySha256"] = {path.name: soak.sha256_file(path) for path in server.parent.glob("MultiFunPlayer.*.dll")}
    report["harnessSha256"] = {str(path.name): soak.sha256_file(path) for path in
                               (Path(__file__), Path(soak.__file__), PROBE / "Program.cs", PROBE / "TCodeWebSocketProbe.csproj")}
    with ExitStack() as stack:
        work = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="mfp-network-output-")))
        udp = stack.enter_context(socket.socket(socket.AF_INET, socket.SOCK_DGRAM))
        udp.bind(("127.0.0.1", 0))
        udp.setblocking(False)
        ws_port, api_port = soak.free_port(), soak.free_port()
        while api_port == ws_port:
            api_port = soak.free_port()
        base = f"http://127.0.0.1:{api_port}"
        peer_base = f"http://127.0.0.1:{ws_port}"
        auth = secrets.token_urlsafe(24)
        env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_", "ASPNETCORE_"))}
        service_env = env | {"ASPNETCORE_URLS": base, "MFP_AUTH_TOKEN": auth, "MFP_PLAYBACK_PROFILE": "portable", "MFP_TICK_HZ": "100"}
        service_env.update({f"MFP_{name.upper()}_ROOT": str(work / name) for name in ("config", "logs", "scripts", "keys")})
        build_dir = work / "build"
        with args.output.with_suffix(".peer-build.log").open("wb") as sink:
            subprocess.run([dotnet, "build", PROBE / "TCodeWebSocketProbe.csproj", "-c", "Release", "-o", build_dir, "--nologo"],
                           stdout=sink, stderr=subprocess.STDOUT, check=True, timeout=90)

        def start(command, cwd, process_env, label):
            with args.output.with_suffix(f".{label}.log").open("wb") as sink:
                process = subprocess.Popen(command, cwd=cwd, env=process_env, stdout=sink, stderr=subprocess.STDOUT)
            stack.callback(lambda: soak.stop_process(process) if process.poll() is None else None)
            return process

        def open_peer(label):
            trace = args.output.with_suffix(f".{label}.jsonl")
            process = start([dotnet, build_dir / "TCodeWebSocketProbe.dll", trace.resolve()], build_dir,
                            env | {"ASPNETCORE_URLS": peer_base}, label)
            until(lambda: soak.request_json(peer_base, "/ready")["ready"], 12, "WebSocket fixture never became ready")
            return process, trace

        def until(predicate, seconds, error):
            deadline = time.monotonic() + seconds
            last = None
            while time.monotonic() < deadline:
                try:
                    if predicate():
                        return
                except RuntimeError as exception:
                    last = exception
                time.sleep(.03)
            raise RuntimeError(f"{error}: {last}")

        def api(path, method="GET", body=None):
            return soak.request_json(base, "/api/v1/" + path, auth, method, body)

        def state():
            return {target["id"]: target for target in api("output-targets")}

        def receive(seconds):
            end = time.monotonic() + seconds
            received = []
            while (remaining := end - time.monotonic()) > 0:
                if select.select([udp], [], [], remaining)[0]:
                    received.append(udp.recv(2048).decode("ascii"))
            return received

        def peer_frames(trace):
            complete, _, _ = trace.read_text(encoding="utf-8").rpartition("\n")
            return [json.loads(line) for line in complete.splitlines()]

        def verify(frames, name):
            matches = [FRAME.fullmatch(" ".join(sorted(text[:-1].split(" ")))) if text.endswith("\n") else None
                       for text in frames]
            require(len(frames) >= 24 and all(matches),
                    f"{name}: unexpected wire commands ({len(frames)}): {frames[:5]}")
            intervals = [int(match[1]) for match in matches]
            middle = statistics.median(intervals)
            require(9 <= middle <= 11 and max(intervals) <= 100, f"{name}: inconsistent time field {intervals}")
            report.setdefault("intervalFieldsMs", {})[name] = {"min": min(intervals), "median": middle, "max": max(intervals)}

        peer, trace_a = open_peer("peer-first")
        service = start([dotnet, server], server.parent, service_env, "service")
        try:
            soak.wait_for_live(base, 15)
            target_ids = ("udp-wire", "ws-wire")
            source = api("media-sources", "POST", {"id": "clock", "name": "Internal", "kind": "internal", "endpoint": ""})
            require(source["connected"], "Internal source did not connect")
            for target_id, protocol, endpoint in ((target_ids[0], "udp", f"127.0.0.1:{udp.getsockname()[1]}"),
                                                   (target_ids[1], "websocket", f"ws://127.0.0.1:{ws_port}/tcode")):
                result = api("output-targets", "POST", {"id": target_id, "name": target_id, "protocol": protocol,
                    "endpoint": endpoint, "updateRateHz": 100, "tcodeOutputPrecision": 4})
                require(result["connected"], f"{protocol} socket could not connect")
            for axis in ("L0", "R0"):
                api(f"device-axes/{axis}", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear"})

            def actions(value):
                return [{"at": 0, "pos": value}, {"at": 90000, "pos": value}]

            name = "network-output.funscript"
            api("scripts", "POST", {"id": name, "content": json.dumps({"actions": actions(34),
                                                                      "axes": [{"id": "R0", "actions": actions(69)}]})})
            api("scripts/load", "POST", {"name": "clock-guard.funscript", "axis": "L0", "content": {"actions": actions(5)}})
            route = {"sourceId": "clock", "outputIds": list(target_ids), "scriptId": name, "scriptMatchMode": "manual", "loopEnabled": False}
            api("runtime/routes", "PUT", {"routes": [route]})
            soak.check_route(base, auth, route)
            api("player/play", "POST", {})
            receive(4.6)
            offset = len(peer_frames(trace_a))
            up = receive(.35)
            ws = peer_frames(trace_a)[offset:]
            verify(up, "UDP datagrams")
            verify([row["text"] for row in ws], "WebSocket messages")
            require({row["peer"] for row in ws} == {1}, "unexpected first WebSocket session count")
            report["initial"] = {"UDP": up, "WebSocket": ws}

            # Kill only the synthetic peer. UDP socket remains active and reads a distinct stream.
            peer.kill()
            peer.wait(10)
            until(lambda: not state()["ws-wire"]["connected"], 6, "WebSocket loss did not become observable")
            report["peerLoss"] = {k: {field: v[field] for field in ("connected", "lastError", "reconnects")}
                                  for k, v in state().items() if k in target_ids}
            udp_during_loss = receive(.35)
            verify(udp_during_loss, "UDP during WebSocket loss")
            report["UDPWhileWebSocketMissing"] = len(udp_during_loss)

            _, trace_b = open_peer("peer-replacement")
            require(api("output-targets/ws-wire/connect", "POST", {})["connected"], "WebSocket manual reconnect failed")
            receive(.4)
            recovered = peer_frames(trace_b)
            verify([row["text"] for row in recovered], "replacement WebSocket")
            require({row["peer"] for row in recovered} == {1} and state()["ws-wire"]["reconnects"] == 1,
                    "replacement peer connection not confirmed")
            report["replacement"] = recovered

            api("player/stop", "POST", {})
            receive(15)
            start_ws = len(peer_frames(trace_b))
            idle_udp = receive(2)
            report["postStop"] = {"settleSeconds": 15, "windowSeconds": 2, "udp": len(idle_udp),
                                  "webSocket": len(peer_frames(trace_b)) - start_ws,
                                  "state": api("status")["state"]}
            require(report["postStop"]["state"] == "Stopped" and not idle_udp and report["postStop"]["webSocket"] == 0,
                    "settled stop still emitted output")
        finally:
            report["gracefulShutdown"] = soak.stop_process(service)
            require(report["gracefulShutdown"], "frozen server did not stop gracefully")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"result": "fail", "scope": "D15 Linux native UDP/WebSocket TCode with software peers; no hardware or NAS"}
    try:
        run(args, report)
        report["result"] = "pass"
    except (OSError, ValueError, KeyError, RuntimeError, subprocess.SubprocessError) as error:
        report["error"] = str(error)
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
