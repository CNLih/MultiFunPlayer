#!/usr/bin/env python3
"""Audit native Linux media-loop clocks, TCP values and isolated media fixtures."""
import argparse
from bisect import bisect_left
import hashlib
import json
import math
from pathlib import Path
import xml.etree.ElementTree as ET

DLLS = {f'MultiFunPlayer.{part}.dll' for part in ('Core','Application','Infrastructure','Server')}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream,'sha256').hexdigest()


def timeline(rows, lo, hi):
    require(rows and all(math.isfinite(t) and type(v) is int and lo <= v <= hi for t,v in rows)
            and all(p[0] <= q[0] for p,q in zip(rows, rows[1:])), 'TCP trace time or L0 range differs')
    return [t for t,_ in rows]


def periods(boundaries, wire, min_period, max_period):
    delta = [b-a for a,b in zip(boundaries, boundaries[1:])]
    min_wire = min((bisect_left(wire,b)-bisect_left(wire,a) for a,b in zip(boundaries,boundaries[1:])), default=0)
    require(len(boundaries) >= 100 and min_wire >= 5 and all(min_period <= p <= max_period for p in delta),
            'missing, doubled, out-of-period or empty loop cycle')
    return [min(delta),max(delta)],min_wire


def internal(report, trace):
    samples, wire = trace['clock'], trace['wire']
    require(all(math.isfinite(t) and math.isfinite(v) for t,v in samples) and
            all(a[0] < b[0] for a,b in zip(samples,samples[1:])), 'nonmonotonic Internal clock samples')
    wraps = [[t1,v0,v1] for (_,v0),(t1,v1) in zip(samples,samples[1:]) if v0-v1 > .075]
    require(all(.505 <= before <= .7200001 and .4 <= after <= .465 for _,before,after in wraps),
            'Internal loop wrapped outside declared sample envelope')
    t = timeline(wire,1999,8001)
    period, min_wire = periods([t for t,_,_ in wraps],t,.105,.40)
    lv = [v for _,v in wire]
    obs, neg = report['observed'],report['negativeCases']
    require(obs == dict(wraps=wraps,periodSeconds=period,frames=len(wire),minFramesPerCompleteInterval=min_wire,
                       l0Range=[min(lv),max(lv)]) and max(lv)-min(lv)>=2500 and min(lv)<=2200,
            'Internal reported loop metrics differ from raw evidence')
    require(all(neg[k] is True for k in ('pausePreserved','lateAttachmentGated','farSeekCleared','deleteCleared',
            'stopCleared','replacementCleared','rebindInactive')) and
            [neg[k] for k in ('reversed','outsideMedia','differentOwnerRejected','unbound')] == [400,409,409,404],
            'Internal loop negative controls differ')
    return dict(cycles=len(wraps),periodSeconds=period,wireFrames=len(wire),minFramesPerCompleteInterval=min_wire)


def external(report, trace, manual):
    commands, wire = trace['controls'], trace['wire']
    require(all(math.isfinite(t) and target == .35 and type(applied) is bool for t,target,applied in commands)
            and all(p[0]<q[0] for p,q in zip(commands,commands[1:]))
            and commands[0][2] is commands[-1][2] is False, 'missing delayed or timed-out HTTP control')
    t = timeline(wire,2399,7601)
    completed = [t for t,_,applied in commands if applied]
    period, min_wire = periods(completed,t,.75,1.25)
    observed = report['cycles']
    require(len(completed)==observed['confirmedLoopSeeks'] and len(wire)==observed['wireFrames']
            and min_wire==observed['minWireFramesPerCompleteInterval']
            and all(abs(x-y)<1e-6 for x,y in zip(period,observed['periodS'],strict=True)), 'external cycle counters disagree')
    require(report['acceptedButUnconfirmed']['wireFrames']==0 and report['acceptedButUnconfirmed']['independentFrames']>0
            and report['timeoutNoOutputOrRetry'] is report['clearRestoredPublication'] is True, 'failed to fence unconfirmed media or recover')
    expected = [(1.65,False,'direct',True),(3.14,False,'direct',False),(3.15,True,'bookmark',True)]
    for m,s,(target,cleared,method,has_wire) in zip(manual,report['manualSeeks'],expected,strict=True):
        require(m['target']==s['target']==target and s['cleared'] is cleared and s['destination']==method
                and s['preConfirmationFrames']==0 and s['postConfirmationFrames']==len(m['wire']) and bool(m['wire']) is has_wire
                and m['before']=='awaiting-observation' and m['after']['active'] is (not cleared)
                and m['acceptedCommandAt']<m['quietStart']<m['appliedAt'], 'external explicit-seek acknowledgement or margin differs')
        if not cleared:
            require(m['after']['phase']=='running' and m['after']['startSeconds']==1.35 and m['after']['endSeconds']==2.15,
                    'near seek modified segment boundaries')
        if has_wire:
            require(all(t>=m['appliedAt'] for t in timeline(m['wire'],0,9999)), 'explicit seek leaked a pre-observation TCP frame')
    return dict(cycles=len(completed),periodSeconds=period,wireFrames=len(wire),minFramesPerCompleteInterval=min_wire,
                manualSeeks=len(manual))


def audit(root, freeze, adapter_build):
    hashes={}
    build={name:sha(freeze/'server'/name) for name in sorted(DLLS)}
    manifest={name:h for h,name in (row.split() for row in (freeze/'build-sha256.txt').read_text().splitlines())}
    require(all(manifest.get(f'server/{name}')==value for name,value in build.items()),'frozen assembly mismatch')
    def read(name, expected=None):
        path=root/name
        hashes[name]=sha(path)
        require(expected is None or expected==hashes[name],f'{name}: raw trace hash differs')
        return json.loads(path.read_text())

    loops={}
    for profile in ('linux','fnos-flag'):
        for kind in ('internal','jellyfin','emby'):
            name=f'{kind}-{profile}'
            r=read(name+'.json')
            require(r['status']=='pass' and r['assemblySha256']==build and r['requestedCycles']==100
                    and r['profile']==profile and (kind=='internal' or r['kind']==kind),f'{name}: insufficient frozen scope')
            trace=read(name+'.trace.json',r['traceSha256'])
            loops[name]=internal(r,trace) if kind=='internal' else external(r,trace,read(name+'.manual-trace.json',r['manualTraceSha256']))
    config=read('interpolation-config.json')
    require(config['result']=='pass' and config['serverSha256']==build['MultiFunPlayer.Server.dll']
            and config['cleanInstall']==dict.fromkeys(('L0','L1','L2','R0'),'Pchip')
            and config['loadedSchema1']==(config['cleanInstall']|{'L0':'Linear'}) and config['savedSchema']==3
            and config['afterRestart']=={'L0':'Linear','L1':'Pchip','L2':'Makima','R0':'Step'},'interpolation defaults/migration differ')
    calibration=read('target-axis-isolation.json')
    smart=read('smart-limit-platforms.json')
    home=read('auto-home-platforms.json')
    require(all(x['result']=='pass' and x['assemblySha256']==build and set(x['profiles'])=={'linux','fnosFlag'}
                for x in (calibration,smart,home)), 'calibration/limits profile or build differs')
    cal_frames=0
    expected=[('independent-ranges-and-suppression',{'L0':3740}),('invalid-edit-keeps-both-live',{'L0':3740}),
              ('edit-a-leaves-original-b-connection',{'L0':6319,'R0':1670})]
    for key,profile in calibration['profiles'].items():
        require(profile['gracefulShutdown'] is True and profile['bOriginalConnectionAfterEdit']>=24
                and (profile['calibratedRouteL0'],profile['calibratedGlobalGuardL0'])==('0.58','0.26'),'target edit perturbed reference connection')
        for case,left in expected:
            for obs,value in zip(profile['cases'][case],(left,{'L0':4560,'R0':6699}),strict=True):
                require(obs['expected']==value and len(obs['frames'])>=22 and all(f==value for f in obs['frames']), 'unexpected target range or axis')
                cal_frames+=len(obs['frames'])
        controls = (
            (smart, 'smart-limit', {'smartLimitInputAxis':'L0','smartLimitMode':'Value','smartLimitTarget':.2,
             'smartLimitPoints':[{'x':0,'y':100},{'x':50,'y':50},{'x':100,'y':0}]},
             {'custom-persisted':5000,'explicit-empty-disables-limit':7999}),
            (home, 'auto-home', {'autoHomeEnabled':True,'autoHomeInsideScript':True,'autoHomeDelay':.1,
             'autoHomeDuration':.2,'autoHomeTarget':.25},
             {'auto-home-inside-persisted':2500,'inside-disabled-retains-running-script':7999}),
        )
        for report, name, settings, values in controls:
            branch=report['profiles'][key]
            require(report['policy']==name and branch['fnosMarker'] is (key=='fnosFlag')
                    and branch['persistedControl']==settings and branch['cases'].keys()==values.keys(),
                    'smart limit/home persisted control differs')
            for kind,v in values.items():
                case=branch['cases'][kind]
                require(case['expected']=={'L0':2000,'R0':v} and len(case['wire'])>=20
                        and all(value=={'L0':2000,'R0':v} for value in case['wire']), 'smart limit/home wire differs')
    def trx(name, cases, dependencies, parts):
        path=root/(name+'.trx')
        hashes[path.name]=sha(path)
        results=ET.parse(path).findall('.//{*}UnitTestResult')
        for part in parts:
            require(sha(dependencies/part)==build[part],f'{name}: test build dependency differs')
        require(len(results)==len(cases) and all(r.get('outcome')=='Passed' for r in results)
                and all(any(case in r.get('testName','') for r in results) for case in cases),f'{name}: missing or failing adapter fixture')
        return len(results)
    adapters=trx('adapter',('kind: Emby','kind: Jellyfin','reads_plex','reads_vlc','reads_mpc','reconnects_after_remote',
                           'OfsWebSocketAdapter_round_trips','OfsWebSocketAdapter_rejects','headers_arrive_but_the_body_stalls'),
                 adapter_build,DLLS-{'MultiFunPlayer.Server.dll'})
    fresh=trx('freshness',('Stale_http_route_suspends_real_tcp_output_and_an_identical_poll_wakes_it',),root/'server-test-build',DLLS)
    return dict(status='pass',scope='Linux native Internal and protocol fixtures; fnOS flag only, no media vendor, NAS or hardware',
                assemblySha256=build,loops=loops,calibrationFrames=cal_frames,adapterCases=adapters,freshnessCases=fresh,evidenceSha256=hashes)


def main():
    p=argparse.ArgumentParser(description=__doc__)
    for name in ('evidence','freeze','adapter-build','output'):
        p.add_argument('--'+name,type=Path,required=True)
    args=p.parse_args()
    try:
        result=audit(args.evidence,args.freeze,args.adapter_build)
    except (OSError,ValueError,KeyError,TypeError,IndexError,AttributeError,ET.ParseError) as error:
        result=dict(status='fail',reason=str(error))
    args.output.write_text(json.dumps(result,indent=2)+'\n')
    print(f"{result['status']}: {args.output}")
    return int(result['status']!='pass')


if __name__=='__main__':
    raise SystemExit(main())
