#!/usr/bin/env python3
"""Independently confirm the stock TCP A07 counterexample from its raw pre-seek prefix."""

import argparse
import hashlib
import json
from pathlib import Path
import re

DLLS = {f'MultiFunPlayer.{name}.dll' for name in ('Core', 'Application', 'Infrastructure', 'Server')}
L0 = re.compile(rb'L0([0-9]{4})(?:I[0-9]+)?')


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def need(condition, message):
    if not condition:
        raise ValueError(message)


def audit_case(case, prefix):
    duration = case['requestedReadStallSeconds']
    need(case['result'] == 'fail' and case['gracefulShutdown'] is True
         and case['failures'] == ['pre-seek TCP lines replayed after the peer resumed reading'],
         'not an isolated replay failure')
    need(type(case['oldPrefixStartsPartial']) is bool and
         len(prefix) == case['bytesAlreadyQueuedOnSlowPeerBeforeSeek'] > 0 and
         case['bytesQueuedOnSlowPeerAtResume'] >= len(prefix), 'prefix does not close against FIONREAD')
    complete = prefix.split(b'\n')[:-1]
    if case['oldPrefixStartsPartial']:
        complete = complete[1:]
    values = []
    for line in complete:
        matches = [int(m[1]) for field in line.split() if (m := L0.fullmatch(field))]
        need(len(matches) == 1 and 1998 <= matches[0] <= 2001, 'queued line is not the original L0 plateau')
        values.append(matches[0])
    need(len(values) == case['oldCompleteLinesDeliveredAfterResume'] > 0, 'old line count does not reconcile')
    need(7998 <= case['slowFinalL0'] <= 8001 and 8998 <= case['healthyFinalL0'] <= 9001
         and duration <= case['actualReadStallSeconds'] <= duration + .5
         and case['healthyFramesDuringStall'] >= duration * 90, 'healthy control or recovery was not demonstrated')
    return {'stallSeconds': duration, 'preSeekBytesRecoveredAfterResume': len(prefix),
            'oldCompleteLines': len(values), 'healthyFramesDuringStall': case['healthyFramesDuringStall']}


def audit(report_path, frozen):
    report = json.loads(report_path.read_text(encoding='utf-8'))
    assemblies = {name: sha(frozen / name) for name in sorted(DLLS)}
    need(report['assemblySha256'] == assemblies and report['result'] == 'fail'
         and [c['requestedReadStallSeconds'] for c in report['cases']] == [1, 5],
         'wrong frozen build, result or measurement coverage')
    cases = []
    for case in report['cases']:
        path = report_path.with_suffix(f".{case['requestedReadStallSeconds']}s.old-tcp.bin")
        digest = sha(path)
        need(digest == case['oldPrefixSha256'], 'raw prefix hash differs')
        cases.append({**audit_case(case, path.read_bytes()), 'prefixSha256': digest})
    return {'status': 'confirmed-failure', 'scope': 'Linux software TCP receiver, not actuator execution',
            'reportSha256': sha(report_path), 'assemblySha256': assemblies, 'cases': cases}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('report', 'frozen', 'output'):
        parser.add_argument('--' + name, type=Path, required=True)
    args = parser.parse_args()
    try:
        report = audit(args.report, args.frozen)
    except (ValueError, OSError, KeyError, TypeError) as error:
        report = {'status': 'invalid-evidence', 'error': str(error)}
    args.output.write_text(json.dumps(report, indent=2, allow_nan=False) + '\n', encoding='utf-8')
    print(f"{report['status']}: {args.output}")
    return int(report['status'] != 'confirmed-failure')


if __name__ == '__main__':
    raise SystemExit(main())
