#!/usr/bin/env python3
"""Audit same-freeze script and loopback protocol captures; no device execution."""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET

PARTS = {f'MultiFunPlayer.{p}.dll' for p in ('Application', 'Core', 'Infrastructure', 'Server')}
FIELD = re.compile(r'([A-Z][0-9])([0-9]{4})(?:I[0-9]+)?')
AXES = {
    'standalone-multi-axis': {'L0': 20, 'R2': 70}, 'switch-clears-old-axis': {'L0': 42},
    'separate-axis-sidecar': {'L0': 30, 'R1': 65}, 'replaced-sidecar-invalidates-active-base': {'L0': 30, 'R1': 82},
    'multi-axis-file-precedes-sidecars': {'L0': 35, 'R2': 73}, 'link-fills-empty-track': {'L0': 42, 'R2': 42},
    'local-track-precedes-nonpriority-link': {'L0': 20, 'R2': 70}, 'priority-link-overrides-local-track': {'L0': 20, 'R2': 20},
    'detach-baseline': {'L0': 35, 'R2': 73}, 'explicit-detach-auto-homes': {'L0': 35, 'R2': 25},
    'new-resource-clears-detached-history': {'L0': 42},
}


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def need(condition, message):
    if not condition:
        raise ValueError(message)


def decode(line):
    fields = [FIELD.fullmatch(token) for token in line.split()]
    need(fields and all(fields), 'malformed TCode packet')
    values = {f[1]: int(f[2]) for f in fields}
    need(len(values) == len(fields), 'duplicate TCode axis')
    return values


def axes(root, profile, report, hashes):
    name = f'raw-axes-{profile}.wire.jsonl'
    path = root / name
    need(report['wireSha256'] == sha(path) and report['fnosProfile'] is (profile == 'fnos-flag')
         and report['gracefulShutdown'] is True, 'wrong raw axis identity or profile')
    cases = report['cases']
    need(set(cases) == AXES.keys() | {'reject-axis-link-cycle'}
         and cases['reject-axis-link-cycle'] == {'result':'pass','rejected':True,'readback':{'L1':'L2','L2':None}}
         and cases['priority-link-overrides-local-track']['priorityApiReadback'] is True,
         'axis-cycle or priority control not proved')
    counts = Counter()
    with path.open() as trace:
        for line in trace:
            row = json.loads(line)
            case, measured = row['case'], decode(row['line'])
            expected = {k: round(p * 9999 / 100) for k, p in AXES[case].items()}
            need(measured.keys() == expected.keys() and all(abs(measured[k] - n) <= 1 for k, n in expected.items()),
                 f'{profile}: raw axes differ for {case}')
            counts[case] += 1
    need(all(cases[key]['mismatches'] == 0 and cases[key]['result'] == 'pass'
             and cases[key]['expectedPercent'] == AXES[key] and cases[key]['frames'] == counts[key] >= 10
             for key in AXES), 'raw axis case counts do not reconcile')
    hashes[name] = report['wireSha256']
    return {'cases':len(cases),'rawFramesCompared':counts.total()}


def library(profile, report):
    cases = report['checks']
    need(report['fnosProfile'] is (profile == 'fnos-flag') and len(cases) == 6 and
         all(x['result'] == 'pass' for x in cases.values()), 'library scope or checks differ')
    overlap = cases['overlapDeduplication']
    need(overlap['physicalFiles'] == overlap['listed'] == overlap['uniqueIds'] == 93
         and overlap['sameIdListAfterRootOrderReversed'] is True, 'overlapping library paths duplicate content')
    collision, zipped = cases['differentFilesWithSameRelativeId'], cases['zipCatalog']
    need(report['checkedQueryReadIds'] == collision['listedIds'] + zipped['listedIds']
         and len(set(report['checkedQueryReadIds'])) == 3, 'content route IDs not reconciled')
    for entries, expected in ((cases['previousRelativeAliases']['loads'], [.47,.47]),
                              (collision['loads'], [.21,.79]), (zipped['loads'], [.63])):
        need(all(x['status'] == x['seekStatus'] == 200 for x in entries)
             and sorted(round(x['l0'], 6) for x in entries) == expected, 'wrong catalog content')
    need(cases['malformedFunscript']['load']['status'] == 400
         and cases['unreadableScript']['load']['status'] in (403,422), 'script failure mapping not witnessed')
    need(report['csvObservation']['listed'] is False and report['csvObservation']['load']['status'] == 404,
         'CSV behavior changed; update scope rather than relying on earlier uncertainty')
    return {'uniqueScripts':93,'csv':'not supported','invalidHttp':400,'unreadableHttp':cases['unreadableScript']['load']['status']}


def audit(root, freeze):
    hashes = {}
    assemblies = {name: sha(freeze / 'server' / name) for name in sorted(PARTS)}
    recorded = {name: value for value, name in (line.split() for line in
                (freeze / 'build-sha256.txt').read_text().splitlines())}
    need(all(recorded.get(f'server/{name}') == value for name,value in assemblies.items()), 'frozen binaries differ from manifest')

    def report(name, field='assemblySha256'):
        path = root / name
        data = json.loads(path.read_text())
        need(data['result'] == 'pass' and data[field] == assemblies, f'{name}: wrong freeze or unsuccessful run')
        hashes[name] = sha(path)
        return data

    axis, catalog = {}, {}
    for profile in ('linux','fnos-flag'):
        axis[profile] = axes(root, profile, report(f'raw-axes-{profile}.json'), hashes)
        catalog[profile] = library(profile, report(f'library-{profile}.json','productAssemblySha256'))
    sw = report('script-switch-sync.json')
    disabled, default = (sw['cases'][key] for key in ('disabled','default'))
    need(sw['gracefulShutdown'] is True and disabled['readback'][0]['syncOnScriptResourceChanged'] is False
         and len(disabled['values']) >= 12 and set(disabled['values']) == {7999}
         and len(default['values']) >= 12 and 'syncOnScriptResourceChanged' not in default['readback'][0]
         and all(2000 < value <= 7999 for value in default['values']) and default['values'][-1] < default['values'][0],
         'script transition did not isolate on/off synchronization')
    net = report('network.json')
    exchanged = [(net['initial']['UDP'], None), (net['initial']['WebSocket'], 'peer-first'), (net['replacement'], 'peer-replacement')]
    for samples, peer in exchanged:
        packets = [x['text'] for x in samples] if peer else samples
        need(len(packets) >= 20 and all(decode(x) == {'L0':3400,'R0':6899} for x in packets), 'network TCode mismatch')
        if peer:
            path = root / f'network.{peer}.jsonl'
            raw = [json.loads(line) for line in path.read_text().splitlines()]
            need(any(raw[i:i + len(samples)] == samples for i in range(len(raw) - len(samples) + 1)),
                 'WebSocket phase not present in independently saved peer stream')
            hashes[path.name] = sha(path)
    need(net['gracefulShutdown'] is True and net['peerLoss']['udp-wire']['connected'] is True
         and net['peerLoss']['ws-wire']['connected'] is False and net['UDPWhileWebSocketMissing'] >= 20
         and net['postStop']['udp'] == net['postStop']['webSocket'] == 0, 'network failure, isolation or stop not proven')
    fs = report('file-pty.json')
    serial = fs['serial']
    need(serial['distinctPtys'] is serial['faultDetected'] is serial['disconnected'] is True
         and all(len(serial[k].splitlines()) == 32 and all(decode(line) == {'L0':value} for line in serial[k].splitlines())
                 for k,value in (('before',3400),('after',6899))), 'PTY replacement or raw output differs')
    for profile in ('linux','fnos-flag'):
        case = fs['file'][profile]
        need(case['openFaultSurfaced'] is case['appendPreserved'] is case['steadyStopSilent'] is True
             and all(len(case[k]) >= 20 and all(decode(line) == {'L0':3400} for line in case[k])
                     for k in ('beforeReconnect','afterReconnect')), 'file failure, append or stop not proven')
    handy = report('handy.json')['lifecycle']
    body = dict(position=42,duration=50,immediateResponse=True,stopOnTarget=True)
    need(handy['injectedFault'] == [{'body':body,'status':503}] and handy['reconnects'] == 1
         and handy['keyAbsentFromConfigAndApi'] is True and len(handy['handshakes']) == 8
         and all(len(handy[k]) >= 10 and all(x == {'body':body,'status':200} for x in handy[k])
                 for k in ('settledBefore','settledAfter')), 'local Handy retry or redaction not proven')
    trx = root/'buttplug.trx'
    test_node = ET.parse(trx).getroot()
    rows = test_node.findall('.//{*}UnitTestResult')
    count = test_node.find('.//{*}Counters')
    need(len(rows) == 4 and len({row.get('testName') for row in rows}) == 4
         and all(row.get('outcome') == 'Passed' and '.ButtplugOutputAdapterTests.' in row.get('testName','') for row in rows)
         and count.get('passed') == count.get('executed') == '4' and count.get('failed') == '0'
         and all(sha(root/'buttplug-test-build'/p) == assemblies[p] for p in PARTS if p != 'MultiFunPlayer.Server.dll'),
         'Buttplug peer results or test runtime dependencies differ')
    hashes[trx.name] = sha(trx)
    return dict(status='pass', scope='native Linux and same-host fnOS flag; local software peers and PTYs only',
                assemblySha256=assemblies, axes=axis, scriptLibrary=catalog, scriptSwitchModes=2,
                protocols=dict(continuedUdpFrames=net['UDPWhileWebSocketMissing'],webSocketReplacementFrames=len(net['replacement']),
                               framesPerPty=32,handyReconnects=handy['reconnects'],buttplugTests=len(rows)), evidenceSha256=hashes)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    for name in ('evidence','freeze','output'):
        p.add_argument('--'+name, type=Path, required=True)
    args = p.parse_args()
    try:
        result = audit(args.evidence, args.freeze)
    except (ValueError, KeyError, OSError, TypeError, AttributeError, IndexError, ET.ParseError) as exc:
        result = dict(status='fail', reason=str(exc))
    args.output.write_text(json.dumps(result, indent=2) + '\n')
    print(f"{result['status']}: {args.output}")
    return int(result['status'] != 'pass')


if __name__ == '__main__':
    raise SystemExit(main())
