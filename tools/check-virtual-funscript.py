#!/usr/bin/env python3
"""Rebuild an independent numeric oracle for a single-axis user Funscript."""
import argparse
import csv
import importlib.util
import json
from itertools import zip_longest
import math
from pathlib import Path
import subprocess

SPEC=importlib.util.spec_from_file_location('live_funscript',Path(__file__).with_name('check-live-funscript.py'))
fixture=importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(fixture)
sha=fixture.soak.sha256_file
LIBRARIES={'applicationAssemblySha256':'MultiFunPlayer.Application.dll','coreAssemblySha256':'MultiFunPlayer.Core.dll'}


def run(args, report):
    script=args.script.resolve(strict=True)
    ticks, points=fixture.input_track(script)
    times=sorted(set(range(0,ticks[-1]+1001,10)) | {t+d for t in ticks for d in (-1,0,1) if t+d>=0})
    libraries={key:sha(args.frozen_server/name) for key,name in LIBRARIES.items()}
    for key,name in LIBRARIES.items():
        if sha(args.replay.resolve().parent/name)!=libraries[key]:
            raise ValueError(f'replay dependency does not match the frozen build: {name}')
    timeline=args.output/'timeline.jsonl'
    with timeline.open('w',encoding='utf-8') as trace:
        for index,ms in enumerate(times):
            trace.write(json.dumps({'sampleIndex':index,'monotonicUs':ms*1000,'mediaPositionMs':ms,
                                    'playing':True,'playbackSpeed':1})+'\n')
    request=args.output/'request.json'
    request.write_text(json.dumps({'schemaVersion':1,'caseId':'supplied-l0','routeId':'internal','script':str(script),
        'timeline':'timeline.jsonl','singleAxis':'L0','compareAxes':['L0'],'axes':[{'axis':'L0','minimum':0,
        'maximum':1,'interpolation':'Linear','playback':{'autoHomeEnabled':False}}],'sync':{'durationSeconds':0}},indent=2)+'\n',encoding='utf-8')
    candidate=args.output/'candidate'
    with (args.output/'replay.log').open('wb') as log:
        subprocess.run([args.dotnet,str(args.replay.resolve()),str(request.resolve()),str(candidate.resolve())],
                       check=True,timeout=60,stdout=log,stderr=subprocess.STDOUT)
    manifest=json.loads((candidate/'manifest.json').read_text(encoding='utf-8'))
    expected={**libraries,'scriptSha256':sha(script),'requestSha256':sha(request),'timelineSha256':sha(timeline),
              'framesSha256':sha(candidate/'frames.csv'),'samples':len(times),'rows':len(times)}
    if any(manifest.get(key)!=value for key,value in expected.items()):
        raise ValueError('candidate manifest does not bind to verified inputs or binary')
    outliers=0; maximum={'raw':0.,'final':0.}; examples=[]; last=None; in_script=0
    with (candidate/'frames.csv').open(encoding='utf-8',newline='') as stream:
        for index,(at,row) in enumerate(zip_longest(times,csv.DictReader(stream))):
            if (at is None or row is None or int(row['sample_index'])!=index or int(row['monotonic_us'])!=at*1000
                    or float(row['media_position_ms'])!=at or row['axis']!='L0' or row['state']!='playing'):
                raise ValueError(f'unexpected row identity or clock at sample {index}')
            value=None
            if ticks[0]<=at<ticks[-1]:
                value=fixture.linear(ticks,points,at)/100
                last=value
                in_script+=1
            for label,column,want in [('raw','raw_script_value',value),('final','final_value',last)]:
                got=float(row[column]) if row[column] else None
                if want is None and got is None:
                    continue
                if want is not None and got is not None and math.isfinite(got):
                    delta=abs(want-got)
                    maximum[label]=max(maximum[label],delta)
                    if delta<=1e-6:
                        continue
                outliers+=1
                if len(examples)<10:
                    examples.append({'ms':at,'type':label,'expected':want,'received':row[column]})
    report.update(expected, result='pass' if not outliers else 'fail', inScriptSamples=in_script,
                  mismatchedFields=outliers, maxAbsoluteError=maximum, examples=examples)


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    for name in ('script','frozen-server','replay','output'):
        parser.add_argument('--'+name,type=Path,required=True)
    parser.add_argument('--dotnet',default='dotnet')
    args=parser.parse_args()
    args.output.mkdir(parents=True)
    report={'scope':'virtual-linux-clock-vs-independent-linear-oracle-not-Windows','result':'error'}
    try:
        run(args,report)
    except (ValueError,OSError,KeyError,subprocess.SubprocessError) as error:
        report['error']=str(error)
    (args.output/'verification.json').write_text(json.dumps(report,indent=2)+'\n',encoding='utf-8')
    print(f"{report['result']}: {args.output/'verification.json'}")
    return {'pass':0,'fail':1,'error':2}[report['result']]


if __name__=='__main__':
    raise SystemExit(main())
