// Run against a named Linux published DLL; verify host/API bounds and real WebSocket cadence.
import { spawn } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const [dotnet, assembly, reportFile] = process.argv.slice(2);
if (!dotnet || !assembly || !reportFile) throw new Error('Usage: node tools/check-runtime-cadence-contract.mjs DOTNET SERVER_DLL REPORT');
const server = path.resolve(assembly), bin = path.dirname(server), output = path.resolve(reportFile);
const sha = file => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const check = (condition, reason) => { if (!condition) throw new Error(reason); };
const report = { result:'fail', scope:'isolated Linux server and actual WebSocket state stream; no device or NAS', cases:[],
  harnessSha256:sha(fileURLToPath(import.meta.url)), assemblies:Object.fromEntries(fs.readdirSync(bin).filter(x => /^MultiFunPlayer\..*\.dll$/.test(x)).sort().map(name => [name, sha(path.join(bin,name))])) };
fs.mkdirSync(path.dirname(output),{ recursive:true });

async function run(raw, expected, measure) {
  const token = randomBytes(24).toString('hex');
  const hold = net.createServer();
  await new Promise((resolve,reject) => { hold.once('error',reject); hold.listen(0,'127.0.0.1',resolve); });
  const port = hold.address().port;
  await new Promise(resolve => hold.close(resolve));
  const origin = `http://127.0.0.1:${port}`;
  const dirs = fs.mkdtempSync(path.join(os.tmpdir(),'mfp-cadence-contract-'));
  const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^(MFP_|TRIM_|ASPNETCORE_|MultiFunPlayer__)/i.test(k)));
  Object.assign(env,{ ASPNETCORE_URLS:origin, MFP_AUTH_TOKEN:token, MFP_PLAYBACK_PROFILE:'portable', MFP_TICK_HZ:String(raw) });
  for (const suffix of ['config','scripts','keys','logs']) env[`MFP_${suffix.toUpperCase()}_ROOT`] = path.join(dirs,suffix);
  const log = fs.openSync(output.replace(/\.json$/, `.${raw}.server.log`),'w');
  let proc, ws;
  const scenario = { rawHostRate:raw, expectedHostRate:expected };
  report.cases.push(scenario);
  try {
    try { proc = spawn(dotnet,[server],{ env, cwd:bin, stdio:['ignore',log,log] }); } finally { fs.closeSync(log); }
    let live = false;
    for (let tries=0; tries<100 && !live; tries++) {
      try { live = (await fetch(`${origin}/health/live`,{ signal:AbortSignal.timeout(400) })).ok; } catch {}
      if (!live) await delay(100);
    }
    check(live,`Server did not become live for ${raw}`);
    async function api(endpoint, method='GET', data, status=200) {
      const response = await fetch(`${origin}/api/v1/${endpoint}`,{ method, signal:AbortSignal.timeout(3000),
        headers:{ Authorization:`Bearer ${token}`, 'Content-Type':'application/json' }, body:data === undefined ? undefined : JSON.stringify(data) });
      check(response.status===status,`${method} ${endpoint} HTTP ${response.status}; expected ${status}`);
      return response.json();
    }
    scenario.settingsTickHz = (await api('settings')).tickHz;
    scenario.capabilitiesTickHz = (await api('capabilities')).tickHz;
    check(scenario.settingsTickHz===expected && scenario.capabilitiesTickHz===expected,'host cadence config/readback mismatch');
    if (!measure) return;
    const draft = rate => ({ id:`r${rate}`, name:`Boundary ${rate}`, protocol:'file', endpoint:`r${rate}.tcode`,
      enabled:false, autoConnect:false, updateRateHz:rate });
    const accepted = [];
    for (const rate of [1,20,50,100,333]) {
      const saved = await api('output-targets','POST',draft(rate),201);
      check(saved.updateRateHz===rate && !saved.connected,'saved disabled output rate mismatch');
      accepted.push(saved.updateRateHz);
    }
    const rejected = [];
    for (const rate of [0,334]) {
      const result = await api('output-targets','POST',draft(rate),400);
      check(/updateRateHz.*1.*333/.test(result.detail),`rejection did not explain rate bounds: ${JSON.stringify(result)}`);
      rejected.push(rate);
    }
    check((await api('output-targets')).map(x=>x.updateRateHz).sort((a,b)=>a-b).join(',')===accepted.join(','),'rate validation did not persist correctly');
    scenario.acceptedRates=accepted; scenario.rejectedRates=rejected;
    await api('scripts/load','POST',{ name:'rate-ws.funscript', axis:'L0', content:{ actions:[{at:0,pos:0},{at:12000,pos:100}] } });
    const messages = [];
    let failed = false;
    const protocol = 'mfp-auth.'+Buffer.from(token,'utf8').toString('base64url');
    ws = new WebSocket(`ws://127.0.0.1:${port}/hubs/state`,protocol);
    ws.addEventListener('message',event=>{ const state=JSON.parse(event.data); messages.push({at:performance.now(), state:state.state, revision:state.revision}); });
    ws.addEventListener('error',()=>{ failed=true; });
    for (let tries=0; tries<90 && !messages.length && !failed; tries++) await delay(40);
    check(messages.length>0 && !failed && ws.protocol===protocol,'authorized WebSocket did not receive initial state');
    await api('player/play','POST',{});
    await delay(350);
    const start=performance.now();
    await delay(4200);
    const end=performance.now();
    const window = messages.filter(x=> x.state==='Playing' && x.at>=start && x.at<end);
    const rate = (window.length-1)*1000/(window.at(-1)?.at-window[0]?.at);
    check(window.length>=50 && rate>=14 && rate<=20.2 && window.every((x,i)=>!i||x.revision>window[i-1].revision),'WebSocket not decoupled from engine rate');
    const revisionRate = (window.at(-1).revision-window[0].revision)*1000/(window.at(-1).at-window[0].at);
    check(revisionRate>=expected*.90 && revisionRate<=expected*1.10 && revisionRate>rate*4,`measured engine revision rate ${revisionRate} did not match ${expected} independently of push cadence`);
    await api('player/stop','POST',{});
    for (let n=0;n<40 && messages.at(-1)?.state!=='Stopped';n++) await delay(20);
    check(messages.at(-1)?.state==='Stopped' && !failed,'stop event missing');
    const before=messages.length;
    await delay(420);
    check(messages.length===before,'idle state stream still sends repetitive frames');
    scenario.window={ count:window.length, elapsedMs:end-start, statePushHz:rate, engineRevisionHz:revisionRate,
      idleMessages:0, samples:window.map(x=>({ elapsedMs:x.at-start, revision:x.revision })) };
  } finally {
    ws?.close();
    if (proc && proc.exitCode===null && proc.signalCode===null) {
      const stopped=new Promise(resolve=>proc.once('exit',resolve)); proc.kill('SIGTERM');
      await Promise.race([stopped,delay(4000)]);
      if (proc.exitCode===null && proc.signalCode===null) { proc.kill('SIGKILL'); await stopped; }
      check(proc.exitCode===0,'server did not shut down normally');
    }
    fs.rmSync(dirs,{recursive:true,force:true});
  }
}

try {
  for (const [raw,expected,measure] of [[0,1,false],[20,20,false],[50,50,false],['not-a-rate',100,true],[999,333,true]]) await run(raw,expected,measure);
  report.result='pass';
} catch (error) { report.error=String(error); }
fs.writeFileSync(output,JSON.stringify(report,null,2)+'\n');
console.log(`${report.result}: ${output}`);
process.exitCode=report.result==='pass'?0:1;
