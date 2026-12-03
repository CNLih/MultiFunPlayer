#!/usr/bin/env python3
"""Independently read a cooperative TCP gate trace and its original queued prefix."""
import argparse
import hashlib
import json
from pathlib import Path
import re

ASSEMBLIES = {f'MultiFunPlayer.{x}.dll' for x in ('Core', 'Application', 'Infrastructure', 'Server')}
FIELD = re.compile(rb'L0([0-9]{4})(?:I[0-9]+)?')


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def verify(condition, message):
    if not condition:
        raise ValueError(message)


def audit_case(case, prefix, events):
    duration = case['stallSeconds']
    verify(duration in (1, 5) and case['result'] == 'pass' and case['gracefulShutdown'] is True
           and case['routeReadbacksMatch'] is True, 'invalid integration case')
    specified = 'seek' if duration == 1 else 'pause-seek-resume'
    verify(case['operation'] == specified, 'unexpected operation')
    middle = ('pause-ack', 'seek-ack', 'resume-ack') if duration == 5 else ('seek-ack',)
    names = ('offer', 'fence-ack', 'offer', 'sender-disconnected', *middle, 'offer', 'replacement-connected',
             'activate', 'offer', 'offer')
    verify(tuple(event['type'] for event in events) == names, 'incomplete ordering or missing causal marker')
    times = [x['monotonicNs'] for x in events]
    verify(all(type(t) is int and t > 0 for t in times)
           and all(a <= b for a, b in zip(times, times[1:])), 'unsorted or malformed clocks')
    seek = next(x for x in events if x['type'] == 'seek-ack')
    verify(seek['positionSeconds'] >= 30, 'replacement timeline was not confirmed')
    f = next(x for x in events if x['type'] == 'fence-ack')
    act = next(x for x in events if x['type'] == 'activate')
    verify(f['generation'] == 1 and act['generation'] == 2, 'wrong epochs')
    offers = [e for e in events if e['type'] == 'offer']
    verify([e['origin'] for e in offers] == ['positive-control','old-preparsed','old-tcp-prefix',
           'old-late-callback','replacement-tcp'], 'missing queue / socket negative control')
    verify([e['generation'] for e in offers] == [1, 1, 1, 1, 2] and
           [e['admitted'] for e in offers] == [True, False, False, False, True], 'invalid epoch admitted or live epoch blocked')
    for e in offers:
        verify(e['values'] and all(type(x) is int and 0 <= x <= 9999 for x in e['values']), 'malformed modeled execution record')
    lines = prefix.split(b'\n')[:-1]
    if case['oldPrefixStartsPartial']:
        lines = lines[1:]
    old = [int(m[1]) for line in lines for fld in line.split() if (m := FIELD.fullmatch(fld))]
    verify(len(prefix) == case['oldKernelBytesAfterSenderDisconnect'] > 0
           and len(lines) == len(old) == case['oldTCPCompleteLinesDiscarded'] > 0 and old == offers[2]['values']
           and all(1998 <= value <= 2001 for value in old), 'old prefix failed independent TCP reconciliation')
    verify(len(offers[1]['values']) == case['oldAlreadyParsedDiscarded'] == 12
           and len(offers[3]['values']) == case['lateOldCallbackDiscarded'] == 1
           and case['oldEpochAcceptedAfterFence'] == 0, 'incorrect accounting for old queue items')
    new = offers[-1]['values']
    verify(len(new) == case['newEpochAccepted'] >= 500 and new[-1] == case['newEpochFinalL0']
           and 7998 <= new[-1] <= 8001, 'replacement data did not finish on the new route plateau')
    before, after = case['before'], case['after']
    verify(after['healthy']['reconnects'] == before['healthy']['reconnects']
           and after['fenced']['reconnects'] == before['fenced']['reconnects'] + 1
           and after['healthy']['connected'] is True and all(x['failedFrames'] == 0 for x in after.values())
           and case['healthyReceivedAfterActivation'] >= 500, 'healthy TCP control was not isolated')
    return {'operation': specified, 'oldKernelBytesAfterSenderDisconnect': len(prefix),
            'oldTcpLinesDiscarded': len(old), 'otherOldQueueItemsDiscarded': 13,
            'newEpochAdmitted': len(new), 'modeledOldEpochAccepted': 0}


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--report', type=Path, required=True)
    p.add_argument('--frozen', type=Path, required=True)
    p.add_argument('--output', type=Path, required=True)
    args = p.parse_args()
    try:
        run = json.loads(args.report.read_text())
        assembly = {x: sha(args.frozen / x) for x in sorted(ASSEMBLIES)}
        verify(run['result'] == 'pass' and run['assemblySha256'] == assembly
               and [c['stallSeconds'] for c in run['cases']] == [1, 5], 'wrong assembly or incomplete scenario coverage')
        res = []
        for case in run['cases']:
            duration = case['stallSeconds']
            events = args.report.with_suffix(f'.{duration}s.gate.jsonl')
            prefix = args.report.with_suffix(f'.{duration}s.old-tcp.bin')
            verify(sha(events) == case['traceSha256'] and sha(prefix) == case['oldPrefixSha256'], 'gate trace or binary prefix hash mismatch')
            res.append(audit_case(case, prefix.read_bytes(), [json.loads(x) for x in events.read_text().splitlines()]))
        result = {'status': 'pass for cooperative Linux prototype only', 'stockA07': 'fail; no receiver cooperation in stock deployment',
                  'reportSha256': sha(args.report), 'assemblySha256': assembly, 'cases': res}
    except (ValueError, OSError, KeyError, TypeError) as error:
        result = {'status': 'fail', 'error': str(error)}
    args.output.write_text(json.dumps(result, indent=2) + '\n')
    print(f"{result['status']}: {args.output}")
    return int(result['status'] == 'fail')


if __name__ == '__main__':
    raise SystemExit(main())
