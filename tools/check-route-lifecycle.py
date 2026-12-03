#!/usr/bin/env python3
"""Stress exact/fuzzy route binding on a frozen Linux server with real loopback I/O."""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from datetime import datetime, timezone
from http.server import ThreadingHTTPServer
import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
from threading import Event, Thread
import time


SPEC = importlib.util.spec_from_file_location("independent_media_routes", Path(__file__).with_name("check-independent-media-routes.py"))
fixtures = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(fixtures)
soak = fixtures.soak
LIMIT = 3.0
CASES = {"a": ("exact", "a.funscript", 20), "b": ("fuzzy", "Calibration Session.funscript", 80)}


class FuzzyFixture(fixtures.MediaFixture):
    def sessions(self):
        data = super().sessions()
        data[1]["NowPlayingItem"]["Path"] = "/media/Calibration Session Bonus.mp4"
        return data


def binding_matches(routes, connected):
    if not isinstance(routes, list) or len(routes) != len(CASES):
        return False
    actual = {route["sourceId"]: (route["scriptMatchMode"], route["scriptId"], route["outputIds"]) for route in routes}
    return actual == {key: (mode, script if connected else None, [f"target-{key}"])
                      for key, (mode, script, _) in CASES.items()}


def run(args, report):
    server = args.server.resolve(strict=True)
    report["assemblySha256"] = {dll.name: soak.sha256_file(dll) for dll in sorted(server.parent.glob("MultiFunPlayer.*.dll"))}
    report["harnessSha256"] = {f.name: soak.sha256_file(f) for f in
                               map(Path, (__file__, fixtures.__file__, fixtures.probe.__file__, soak.__file__))}
    base = f"http://127.0.0.1:{soak.free_port()}"
    token, media_token = secrets.token_urlsafe(24), secrets.token_urlsafe(24)
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="mfp-route-lifecycle-")))
        env = {key: value for key, value in os.environ.items() if not key.startswith(("MFP_", "TRIM_"))}
        env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_TICK_HZ="100", MFP_PLAYBACK_PROFILE="portable")
        env.update({f"MFP_{name.upper()}_ROOT": str(root / name) for name in ("config", "keys", "scripts", "logs")})
        listeners, endpoints = {}, {}
        media = {"a": fixtures.MediaFixture("a", 1, 1), "b": FuzzyFixture("b", 1, 1)}
        for key, fixture in media.items():
            http = stack.enter_context(ThreadingHTTPServer(("127.0.0.1", 0), fixture.handler(media_token)))
            thread = Thread(target=http.serve_forever, daemon=True)
            thread.start()
            stack.callback(thread.join, 2)
            stack.callback(http.shutdown)
            endpoints[key] = f"http://127.0.0.1:{http.server_port}"
            listener = stack.enter_context(socket.socket())
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            listener.settimeout(LIMIT)
            listeners[key] = listener
        with args.output.with_suffix(".server.log").open("wb") as log:
            process = subprocess.Popen([args.dotnet, str(server)], cwd=server.parent, env=env,
                                       stdout=log, stderr=subprocess.STDOUT)
        all_api = []

        def api(path, method="GET", payload=None, samples=all_api):
            begin = time.monotonic()
            value = soak.request_json(base, f"/api/v1/{path}", token, method, payload)
            took = time.monotonic() - begin
            samples.append({"method": method, "path": path, "seconds": took})
            if took > LIMIT:
                raise RuntimeError(f"{method} {path} exceeded {LIMIT:g} seconds")
            return value

        concurrent = []
        stop_listing = Event()

        def list_during_mutation():
            while not stop_listing.is_set():
                for path in ("runtime/routes", "output-targets", "media-sources"):
                    if not isinstance(api(path, samples=concurrent), list):
                        raise RuntimeError("concurrent list endpoint returned a non-list")
                stop_listing.wait(.02)

        def wait_binding(connected):
            deadline = time.monotonic() + LIMIT
            while True:
                routes = api("runtime/routes")
                if binding_matches(routes, connected) and time.monotonic() <= deadline:
                    return routes
                if time.monotonic() >= deadline:
                    raise RuntimeError(f"bindings did not converge to connected={connected}: {routes!r}")
                time.sleep(.01)

        def switch(key, resource, connected):
            id = key if resource == "media-sources" else f"target-{key}"
            path = "connect" if connected else "disconnect"
            result = api(f"{resource}/{id}/{path}", "POST", {})
            if result["id"] != id or result["connected"] is not connected:
                raise RuntimeError(f"{resource}/{id} did not transition to connected={connected}")

        try:
            soak.wait_for_live(base, 20)
            api("device-axes/L0", "PUT", {"minimum": 0, "maximum": 1, "interpolation": "Linear"})
            routes = []
            for key, (mode, script, level) in CASES.items():
                api("media-sources", "POST", {"id": key, "name": key, "kind": "jellyfin", "endpoint": endpoints[key],
                    "deviceId": f"device-{key}", "secretValue": media_token, "autoConnect": False})
                api("output-targets", "POST", {"id": f"target-{key}", "name": key, "protocol": "tcp",
                    "endpoint": f"127.0.0.1:{listeners[key].getsockname()[1]}", "autoConnect": False, "updateRateHz": 100})
                content = json.dumps({"actions": [{"at": 0, "pos": level}, {"at": 100000, "pos": level}]})
                if api("scripts", "POST", {"id": script, "content": content})["id"] != script:
                    raise RuntimeError("fixture script did not upload")
                routes.append({"sourceId": key, "outputIds": [f"target-{key}"], "scriptMatchMode": mode})
            # Explicitly prove the second path is not an exact-name match.
            switch("b", "media-sources", True)
            exact_only = [routes[0], routes[1] | {"scriptMatchMode": "exact"}]
            api("runtime/routes", "PUT", {"routes": exact_only})
            if api("runtime/routes")[1]["scriptId"] is not None:
                raise RuntimeError("fuzzy case unexpectedly matched with exact mode")
            report["fuzzyNegativeControlPassed"] = True
            switch("b", "media-sources", False)
            api("runtime/routes", "PUT", {"routes": routes})
            report["initialRoutes"] = wait_binding(False)
            with ThreadPoolExecutor(max_workers=1) as worker:
                listing = worker.submit(list_during_mutation)
                try:
                    for cycle in range(1, args.cycles+1):
                        if listing.done():
                            listing.result()  # rethrow a concurrent read failure immediately
                        begin = time.monotonic()
                        for key in CASES:
                            switch(key, "media-sources", True)
                        connected_routes = wait_binding(True)
                        observed, peers = {}, {}
                        with ExitStack() as receivers:
                            for key, (_, _, level) in CASES.items():
                                switch(key, "output-targets", True)
                                peer = receivers.enter_context(listeners[key].accept()[0])
                                peers[key] = peer
                                wire = fixtures.probe.Wire(peer)
                                deadline = time.monotonic() + LIMIT
                                first = None
                                while first is None and time.monotonic() < deadline:
                                    fixtures.probe.drain(min(deadline, time.monotonic()+.04), wire)
                                    expected = round(level*9999/100)
                                    first = next((value for _, value in wire.records if abs(value-expected) <= 1), None)
                                if first is None:
                                    raise RuntimeError(f"cycle {cycle}: no matched TCP L0 for {key}")
                                observed[key] = first
                            for key in CASES:
                                switch(key, "output-targets", False)
                                deadline = time.monotonic() + LIMIT
                                peer = peers[key]
                                while True:
                                    remaining = deadline - time.monotonic()
                                    if remaining <= 0:
                                        raise RuntimeError(f"cycle {cycle}: TCP endpoint {key} did not close")
                                    peer.settimeout(remaining)
                                    if not peer.recv(8192):
                                        break
                        for key in CASES:
                            switch(key, "media-sources", False)
                        disconnected_routes = wait_binding(False)
                        report["cycles"].append({"cycle": cycle, "elapsedSeconds": time.monotonic()-begin,
                            "matched": {r["sourceId"]: r["scriptId"] for r in connected_routes},
                            "droppedBindings": all(route["scriptId"] is None for route in disconnected_routes),
                            "wireL0": observed, "peersClosed": sorted(peers)})
                finally:
                    stop_listing.set()
                    listing.result(LIMIT+1)
            report["finalRoutes"] = wait_binding(False)
            if any(row["connected"] for path in ("output-targets", "media-sources") for row in api(path)):
                raise RuntimeError("target or source remained connected at end")
            report["mediaPolls"] = {key: fixture.polls for key, fixture in media.items()}
        finally:
            report["requestSamples"] = all_api
            report["concurrentListSamples"] = concurrent
            report["gracefulShutdown"] = soak.stop_process(process)
            if not report["gracefulShutdown"]:
                report["failures"].append("server shutdown was not graceful")
    if len(report["cycles"]) != args.cycles or not concurrent:
        report["failures"].append("did not finish the requested cycles and concurrent listing")
    report["maxApiRequestMs"] = max(x["seconds"] for x in all_api + concurrent)*1000


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--cycles", type=int, default=100)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if not 1 <= args.cycles <= 1000:
        parser.error("--cycles must be in 1..1000")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"schemaVersion": 1, "scope": "native-linux-exact-and-fuzzy-routing-lifecycle-real-loopback-io",
              "startedAtUtc": datetime.now(timezone.utc).isoformat(), "apiDeadlineSeconds": LIMIT,
              "requestedCyclesPerMode": args.cycles, "cycles": [], "failures": []}
    try:
        run(args, report)
    except Exception as error:
        report["failures"].append(f"{type(error).__name__}: {error}")
    report["endedAtUtc"] = datetime.now(timezone.utc).isoformat()
    report["result"] = "fail" if report["failures"] else "pass"
    report["meetsD17LifecycleSize"] = report["result"] == "pass" and len(report["cycles"]) >= 100
    args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return 0 if report["result"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
