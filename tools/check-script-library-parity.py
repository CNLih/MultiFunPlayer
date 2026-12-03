#!/usr/bin/env python3
"""Measure script catalog deduplication and compatibility on an isolated Linux HTTP server."""
from contextlib import contextmanager
import argparse
import importlib.util
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen
from zipfile import ZipFile


SPEC = importlib.util.spec_from_file_location("portable_soak", Path(__file__).with_name("run-portable-soak.py"))
soak = importlib.util.module_from_spec(SPEC)


def script(level):
    return json.dumps({"actions": [{"at": 0, "pos": level}, {"at": 1000, "pos": level}]}, ensure_ascii=False)


@contextmanager
def host(args, root, roots):
    base = f"http://127.0.0.1:{soak.free_port()}"
    token = secrets.token_urlsafe(24)
    env = {k: v for k, v in os.environ.items() if not k.startswith(("MFP_", "TRIM_"))}
    env.update(ASPNETCORE_URLS=base, MFP_AUTH_TOKEN=token, MFP_PLAYBACK_PROFILE="portable",
               MFP_SCRIPTS_PATHS=";".join(map(str, roots)))
    env.update({f"MFP_{name.upper()}_ROOT": str(root / name) for name in ("config", "keys", "logs")})
    if args.fnos_profile:
        env.update(MFP_PLATFORM='fnos', MFP_FNOS_SYSTEM_VERSION='profile-test')
    with args.output.with_suffix(".server.log").open("ab") as log:
        process = subprocess.Popen([args.dotnet, str(args.server)], cwd=args.server.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

    def api(path, method="GET", json_body=None):
        body = json.dumps(json_body, ensure_ascii=False).encode() if json_body is not None else None
        req = Request(base + "/api/v1/" + path, data=body, headers={
            "Content-Type": "application/json", "Authorization": f"Bearer {token}"}, method=method)
        try:
            with urlopen(req, timeout=5) as response:
                return response.status, json.loads(response.read())
        except HTTPError as error:
            raw = error.read()
            try:
                payload = json.loads(raw)
            except ValueError:
                payload = None
            return error.code, payload

    try:
        soak.wait_for_live(base, 12)
        if args.fnos_profile:
            status, settings = api('settings')
            if status != 200 or not settings['fnosScriptAccess']['available']:
                raise RuntimeError('fnOS profile was requested but not recognized')
        yield api
    finally:
        if not soak.stop_process(process):
            raise RuntimeError("isolated server did not stop gracefully")


def run(args, report):
    SPEC.loader.exec_module(soak)
    args.server = args.server.resolve(strict=True)
    report["harnessSha256"] = {f.name: soak.sha256_file(f) for f in (Path(__file__), Path(soak.__file__))}
    report["productAssemblySha256"] = {p.name: soak.sha256_file(p) for p in sorted(args.server.parent.glob("MultiFunPlayer.*.dll"))}
    with tempfile.TemporaryDirectory(prefix="mfp-catalog-d12-") as temp:
        root = Path(temp)
        broad = root / "library"
        nested = broad / "上级 目录"
        second = root / "other-library"
        for directory in (nested, second):
            directory.mkdir(parents=True)
        files = [f"片段 校准 {i:03d}.funscript" for i in range(93)]
        for i, name in enumerate(files):
            (nested / name).write_text(script(10 + i % 80), encoding="utf-8")

        def listing(api):
            status, rows = api("scripts")
            if status != 200 or not isinstance(rows, list):
                raise RuntimeError(f"catalog list failed: {status}")
            return [item["id"] for item in rows]

        def load(api, id):
            status, result = api("scripts/load", "POST", {"id": id, "axis": "L0"})
            if status != 200:
                return {"status": status, "problemType": result.get("type") if isinstance(result, dict) else None}
            seek, state = api("player/seek", "POST", {"positionSeconds": .5})
            return {"status": status, "seekStatus": seek, "l0": state.get("axes", {}).get("L0")}

        with host(args, root, (broad, nested)) as api:
            ids = listing(api)
            aliases = [load(api, files[37]), load(api, f"上级 目录/{files[37]}")]
        with host(args, root, (nested, broad)) as api:
            reversed_ids = listing(api)
        first_case = len(ids) == len(set(ids)) == 93 and set(ids) == set(files) and ids == reversed_ids
        aliased = all(s.get("status") == 200 and s.get("seekStatus") == 200 and abs(s.get("l0", -1)-.47) <= 1e-6 for s in aliases)
        report["checks"].update(overlapDeduplication={"result": "pass" if first_case else "fail", "physicalFiles": 93, "listed": len(ids),
                 "uniqueIds": len(set(ids)), "sameIdListAfterRootOrderReversed": ids == reversed_ids},
                 previousRelativeAliases={"result": "pass" if aliased else "fail", "loads": aliases})

        (broad / "collision.funscript").write_text(script(21), encoding="utf-8")
        (second / "collision.funscript").write_text(script(79), encoding="utf-8")
        (broad / "broken.funscript").write_text("{bad JSON", encoding="utf-8")
        privileged = broad / "not-readable.funscript"
        privileged.write_text(script(56), encoding="utf-8")
        privileged.chmod(0)
        with ZipFile(broad / "ZIP Session.zip", "w") as archive:
            archive.writestr("ZIP Session.funscript", script(63))
        (broad / "CSV Session.csv").write_text("at,pos\n0,32\n1000,32\n", encoding="utf-8")
        try:
            with host(args, root, (broad, nested, second)) as api:
                ids = listing(api)
                visible_collision = [id for id in ids if id.endswith("collision.funscript")]
                loaded = [load(api, id) for id in visible_collision]
                same_id = len(visible_collision) != len(set(visible_collision))
                levels = {round(v["l0"], 2) for v in loaded if v.get("l0") is not None}
                report["checks"]["differentFilesWithSameRelativeId"] = {
                    "result": "pass" if not same_id and levels == {.21, .79} else "fail", "listedIds": visible_collision, "loads": loaded}
                archive_ids = [id for id in ids if "ZIP Session" in id]
                archive_loads = [load(api, id) for id in archive_ids or ["ZIP Session.zip"]]
                archive_readable = any(row.get("status") == 200 and row.get("seekStatus") == 200
                                       and abs(row.get("l0", -1) - .63) <= 1e-6 for row in archive_loads)
                if args.require_content_endpoint:
                    for read_id in [*visible_collision, *archive_ids]:
                        status, item = api("script-content?" + urlencode({"id": read_id}))
                        if status != 200 or item.get("script", {}).get("id") != read_id:
                            raise RuntimeError(f"query-based read did not preserve the listed ID: {read_id}")
                    report["checkedQueryReadIds"] = visible_collision + archive_ids
                report["checks"]["zipCatalog"] = {"result": "pass" if archive_readable else "fail",
                                                    "listedIds": archive_ids, "loads": archive_loads}
                report["csvObservation"] = {"listed": any(id.startswith("CSV Session") for id in ids), "load": load(api, "CSV Session.csv")}
                broken = load(api, "broken.funscript")
                report["checks"]["malformedFunscript"] = {"result": "pass" if broken["status"] == 400 else "fail", "load": broken}
                if os.access(privileged, os.R_OK):
                    report["checks"]["unreadableScript"] = {"result": "unverified", "reason": "host user bypasses file read permissions"}
                else:
                    unreadable = load(api, "not-readable.funscript")
                    report["checks"]["unreadableScript"] = {
                        "result": "pass" if unreadable["status"] in (403, 422) and unreadable.get("problemType") else "fail", "load": unreadable}
        finally:
            privileged.chmod(0o600)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", required=True, type=Path)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--require-content-endpoint", action="store_true")
    parser.add_argument("--fnos-profile", action="store_true", help="exercise same-host fnOS profile only")
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    report = {"scope": "isolated-linux-script-catalog-API", "checks": {}, "result": "error", "fnosProfile": args.fnos_profile}
    try:
        run(args, report)
        report["result"] = "pass" if all(result["result"] == "pass" for result in report["checks"].values()) else "fail"
    except (OSError, ValueError, RuntimeError, KeyError) as error:
        report["error"] = str(error)
    args.output.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"{report['result']}: {args.output}")
    return {"pass": 0, "fail": 1, "error": 2}[report["result"]]


if __name__ == "__main__":
    raise SystemExit(main())
