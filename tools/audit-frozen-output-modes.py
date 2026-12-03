#!/usr/bin/env python3
"""Audit fixed/polled TCode output under Linux and its same-host fnOS flag."""
import argparse
from decimal import Decimal, ROUND_HALF_UP
import hashlib
import json
from pathlib import Path
import re

DLLS = {f'MultiFunPlayer.{p}.dll' for p in ('Core','Application','Infrastructure','Server')}
ZERO = dict.fromkeys(('failedFrames','coalescedFrames','supersededFrames','reconnects'), 0)


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def digits(percent, lo=0, hi=100):
    # Apply the mechanical range once and reproduce the positive TCode
    # integer rounding without relying on either fixture's expected strings.
    scaled = (Decimal(lo) + Decimal(hi-lo)*Decimal(percent)/100)*Decimal('99.99')
    return f'{int(scaled.quantize(Decimal(1), rounding=ROUND_HALF_UP)):04d}'


def fixed(r, fnos):
    require(r['fnosProfile'] is fnos and r['gracefulShutdown'] is True and
            r['targetCounters'] == {'dirty':ZERO,'offload':ZERO}, 'fixed profile or counters differ')
    dirty, off = (r['cases'][kind] for kind in ('dirty','offload'))
    mode = 'FixedUpdate'
    require(dirty['optionReadback'] == dict(updateType=mode,sendDirtyValuesOnly=True)
            and off['optionReadback'] == dict(updateType=mode,offloadElapsedTime=True)
            and r['cases']['polled']['result'] == 'separate-check', 'fixed options scope differs')
    for d,o,pct in zip(dirty['plateaus'],off['plateaus'],(27,73),strict=True):
        require(d['positionTCode']==o['positionTCode']==int(digits(pct)) and d['wireFrames']==d['withTimeField']==0
                and d['wireLines']==[] and o['withTimeField']==0 and o['wireFrames']==len(o['wireLines'])>=30
                and all(x=='L0'+digits(pct) for x in o['wireLines']), 'unexpected steady-state fixed output')
    for name in ('scriptChange','sameValueSeek'):
        require(re.fullmatch('L0'+digits(73)+r'I[1-9][0-9]*',dirty[name]), f'{name}: changed/timed reseed absent')
    attempts=r['repeatSwitches']
    require(len(attempts)==100,'incomplete fixed switch stress')
    total=0
    for i,row in enumerate(attempts):
        pct,old=(73,27) if i%2 else (27,73)
        target,previous='L0'+digits(pct),'L0'+digits(old)
        fast=row['offloadLines']
        require(row['cycle']==i+1 and row['positionTCode']==int(digits(pct)) and len(row['dirtyLines'])==1
                and re.fullmatch(target+r'I[1-9][0-9]*',row['dirtyLines'][0]) and target in fast,
                f'fixed cycle {i+1}: missing timed single update or untimed progression')
        boundary=fast.index(target)
        require(all(s==previous for s in fast[:boundary]) and len(fast)-boundary>=15
                and all(s==target for s in fast[boundary:]), f'fixed cycle {i+1}: resumed plateau drift or time field')
        total+=len(fast)-boundary
    return dict(switches=len(attempts),dirtyCommands=len(attempts),stableUntimedCommands=total)


def polled(r, path, fnos):
    prefix='fnos-flag-on-linux' if fnos else 'linux'
    require(r['profile']==prefix and r['gracefulShutdown'] is True, 'polled profile or termination differs')
    keys=[(1000,20),(1500,90),(1750,10),(2250,50)]
    def event(index, lo=0, hi=100):
        return f'L0{digits(keys[index][1],lo,hi)}I{keys[index][0]-keys[index-1][0]}'
    expected={name:{'a':[],'b':[]} for name in ('unbound','global','missing-first-duration','reconnect-no-history')}
    expected['first-segment']={'a':[event(1,20,80)],'b':[event(1)]}
    expected['next-segment']={'a':[event(2,20,80)],'b':[event(2)]}
    expected['reassign-boundary']={'a':[],'b':[event(2)]}
    expected['removed-and-new-owner']={'a':[],'b':[event(3)]}
    windows=r['windows']
    require(windows.keys()==expected.keys() and all(set(window)=={'a','b','fixed'}
            and {axis:window[axis] for axis in ('a','b')}==expected[name] for name,window in windows.items()),
            'polled keyframe bytes, routing, or silent absence of duration disagree')
    diagnostics=r['diagnostics']
    require(set(diagnostics)=={'a','b','fixed'} and diagnostics['fixed']['updateType']=='FixedUpdate', 'polled routing diagnosis differs')
    for id,count,reconnect in (('a',2,1),('b',4,0)):
        item=diagnostics[id]
        require(item['sentFrames']==count and item['reconnects']==reconnect and item['failedFrames']==0
                and item['coalescedFrames']==0 and item['updateType']=='PolledUpdate', 'polled counters differ')
    raw=path.with_suffix('.fixed.tcode')
    require(sha(raw)==r['fixedWireSha256'], 'parallel fixed output raw hash differs')
    data=raw.read_bytes()
    lines=data.splitlines()
    require(data.endswith(b'\n') and r['fixedWireFrames']==len(lines)>=100
            and all(re.fullmatch(rb'L0[0-9]{4}',line) for line in lines)
            and [line.decode('ascii') for line in lines] == [text for window in windows.values() for text in window['fixed']],
            'parallel fixed output not completely untimed or disagrees with the windows')
    return dict(windows=len(expected),polledCommands=6,parallelFixedUntimedFrames=len(lines),rawFixedSha256=sha(raw))


def audit(root, freeze):
    build={name:sha(freeze/'server'/name) for name in sorted(DLLS)}
    manifest={name:value for value,name in (x.split() for x in (freeze/'build-sha256.txt').read_text().splitlines())}
    require(all(manifest.get(f'server/{name}')==value for name,value in build.items()), 'frozen assemblies differ')
    reports={}
    profiles={}
    for flag,suffix in ((False,'linux'),(True,'fnos')):
        paths=[root/f'{prefix}-{suffix}.json' for prefix in ('fixed','polled-raw')]
        data=[json.loads(p.read_text()) for p in paths]
        require(all(r['assemblySha256']==build and r['result']=='pass' for r in data), 'output mode result or build differs')
        profiles[suffix]=dict(fixed=fixed(data[0],flag),polled=polled(data[1],paths[1],flag))
        reports.update({p.name:sha(p) for p in paths})
    return dict(status='pass',scope='frozen Linux TCP software peers and same-host fnOS flag; no NAS/WPF/device; not A07',
                assemblySha256=build,profiles=profiles,reportSha256=reports)


def main():
    p=argparse.ArgumentParser(description=__doc__)
    for name in ('evidence','freeze','output'):
        p.add_argument('--'+name,type=Path,required=True)
    args=p.parse_args()
    try:
        r=audit(args.evidence,args.freeze)
    except (OSError,ValueError,KeyError,TypeError,IndexError,AttributeError) as error:
        r=dict(status='fail',reason=str(error))
    args.output.write_text(json.dumps(r,indent=2)+'\n')
    print(f"{r['status']}: {args.output}")
    return int(r['status']!='pass')


if __name__=='__main__':
    raise SystemExit(main())
