// Real Linux HTTP + Chromium + TCP. Remote media is a loopback Jellyfin fixture.
import { spawn } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import { createRequire } from 'node:module';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const [dotnet, serverPath, reportPath] = process.argv.slice(2);
if (!dotnet || !serverPath || !reportPath) throw new Error('Usage: node tools/check-browser-segment-loop.mjs DOTNET SERVER_DLL REPORT');
const { chromium } = createRequire(new URL('../Source/MultiFunPlayer.Web/package.json', import.meta.url))('playwright');
const server = path.resolve(serverPath), directory = path.dirname(server), output = path.resolve(reportPath);
fs.mkdirSync(path.dirname(output), { recursive: true });
const sha = file => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const require = (condition, reason) => { if (!condition) throw new Error(reason); };
const report = {
  result: 'fail', scope: 'real Linux API, Chromium and TCP; Jellyfin protocol fixture, no vendor or hardware', views: [],
  assemblySha256: Object.fromEntries(fs.readdirSync(directory).filter(x => /^MultiFunPlayer\..*\.dll$/.test(x)).map(x => [x, sha(path.join(directory, x))])),
  indexSha256: sha(path.join(directory,'wwwroot/index.html')), harnessSha256: sha(fileURLToPath(import.meta.url)),
};
const auth = randomBytes(24).toString('hex'), mediaAuth = randomBytes(24).toString('hex');
const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'mfp-segment-web-'));
const sockets = new Set();
const hosts = [];
const listen = host => new Promise((resolve, reject) => {
  host.once('error', reject); host.listen(0, '127.0.0.1', () => resolve(host.address().port));
});
const close = server => new Promise(resolve => server.close(resolve));
const until = async (check, msg, timeout = 8000) => {
  const deadline = performance.now() + timeout;
  do { if (await check()) return; await delay(25); } while (performance.now() < deadline);
  throw new Error(msg);
};

function makeWire() {
  const rows = [];
  const host = net.createServer(sock => {
    sockets.add(sock); sock.setEncoding('ascii');
    let partial = '';
    sock.on('data', data => {
      const lines = (partial + data).split('\n'); partial = lines.pop();
      for (const line of lines) {
        const match = line.match(/(?:^| )L0(\d{4})(?:I\d+)?(?: |$)/);
        rows.push({ at: performance.now(), l0: match ? Number(match[1]) : null });
      }
    });
    sock.on('error', () => {}); sock.on('close', () => sockets.delete(sock));
  });
  hosts.push(host);
  return { host, rows };
}

const remote = { position: 2.6, anchor: performance.now(), hold: true, seeks: [], polls: 0 };
function moveRemote(position) { remote.position = position; remote.anchor = performance.now(); }
const media = http.createServer((request, response) => {
  const reply = (status, body) => { response.writeHead(status, { 'Content-Type': 'application/json' }); response.end(JSON.stringify(body)); };
  const resource = new URL(request.url, 'http://127.0.0.1');
  if (request.headers['x-mediabrowser-token'] !== mediaAuth) return reply(401, {});
  if (request.method === 'GET' && resource.pathname === '/System/Ping') return reply(200, 'Loopback');
  if (request.method === 'GET' && resource.pathname === '/Sessions') {
    remote.polls++;
    return reply(200, [{ Id: 'browser-session', DeviceId: 'browser-device',
      PlayState: { PositionTicks: Math.round(Math.min(90, remote.position + (performance.now() - remote.anchor) / 1000) * 1e7), IsPaused: false, PlaybackRate: 1 },
      NowPlayingItem: { Id: 'browser-media', Path: '/browser.mp4', RunTimeTicks: 900000000 } }]);
  }
  if (request.method === 'POST' && resource.pathname === '/Sessions/browser-session/Playing/Seek') {
    const target = Number(resource.searchParams.get('SeekPositionTicks')) / 1e7;
    remote.seeks.push({ at: performance.now(), target, applied: !remote.hold });
    if (!remote.hold) moveRemote(target);
    return reply(200, {});
  }
  return reply(404, {});
});
hosts.push(media);
const internalWire = makeWire(), externalWire = makeWire();
let browser, proc;
try {
  const reservation = net.createServer();
  const port = await listen(reservation); await close(reservation);
  const base = `http://127.0.0.1:${port}`;
  const [mediaPort, internalPort, externalPort] = await Promise.all([listen(media), listen(internalWire.host), listen(externalWire.host)]);
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !/^(MFP_|TRIM_|ASPNETCORE_)/.test(key)));
  Object.assign(env, { ASPNETCORE_URLS: base, MFP_AUTH_TOKEN: auth, MFP_TICK_HZ: '100', MFP_PLAYBACK_PROFILE: 'portable' });
  for (const key of ['config', 'scripts', 'keys', 'logs']) env[`MFP_${key.toUpperCase()}_ROOT`] = path.join(temp,key);
  const log = fs.openSync(output.replace(/\.json$/, '') + '.server.log', 'w');
  try { proc = spawn(dotnet, [server], { cwd: directory, env, stdio: ['ignore', log, log] }); } finally { fs.closeSync(log); }
  await until(async () => { try { return (await fetch(`${base}/health/live`, { signal: AbortSignal.timeout(400) })).ok; } catch { return false; } }, 'Linux server never became live');
  async function api(resource, method = 'GET', body) {
    const response = await fetch(`${base}/api/v1/${resource}`, { method, signal: AbortSignal.timeout(5000),
      headers: { Authorization: `Bearer ${auth}`, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
    require(response.ok, `${method} ${resource} HTTP ${response.status}`); return response.json();
  }
  const actions = pairs => pairs.map(([at,pos]) => ({ at, pos }));
  await api('device-axes/L0','PUT',{ minimum:0, maximum:1, interpolation:'Linear', autoHomeEnabled:false });
  const guard = { axis:'L0', name:'guard.funscript', content:{ actions:actions([[0,4],[90000,4]]) } };
  await api('scripts','POST',{ id:'chapter.funscript', content:JSON.stringify({ actions:actions([[0,5],[400,22],[850,65],[1500,94],[90000,94]]),
    metadata: { chapters:[{ name:'Intro', startTime:'00:00:00.400', endTime:'00:00:00.850' }] } }) });
  await api('scripts','POST',{ id:'external.funscript', content:JSON.stringify({ actions:actions([[0,0],[350,24],[1150,76],[1500,100],[90000,100]]) }) });
  await api('media-sources','POST',{ id:'clock', kind:'internal', name:'Internal', endpoint:'' });
  await api('media-sources','POST',{ id:'external', kind:'jellyfin', name:'Observed Jellyfin', endpoint:`http://127.0.0.1:${mediaPort}`,
    deviceId:'browser-device', secretValue:mediaAuth });
  for (const [id, endpoint] of [['inner', internalPort], ['outer', externalPort]]) {
    const wire = await api('output-targets','POST',{ id, name:id, protocol:'tcp', endpoint:`127.0.0.1:${endpoint}`, updateRateHz:100 });
    require(wire.connected, `disconnected wire ${id}`);
  }
  const routes = ['clock', 'external'].map((id, i) => ({ sourceId:id, outputIds:[i ? 'outer':'inner'],
    scriptMatchMode:'manual', scriptId:i ? 'external.funscript':'chapter.funscript', syncOnScriptResourceChanged:false }));
  await api('runtime/routes','PUT',{ routes });
  browser = await chromium.launch({ headless:true });
  for (const viewport of [{ width:1120, height:860 }, { width:393, height:727 }]) {
    const test = { viewport, requests: [], clockRequests: [], trace: {} }; report.views.push(test);
    const page = await browser.newPage({ viewport, locale:'en-US' });
    const errors = [];
    try {
      await api('runtime/routes/clock/segment-loop','DELETE');
      await api('runtime/routes/external/segment-loop','DELETE');
      await api('player/pause','POST',{}); await api('player/seek','POST',{ positionSeconds:.6 });
      remote.hold = true; moveRemote(2.6);
      await page.addInitScript(key => { localStorage.setItem('mfp_lang','en'); localStorage.setItem('mfp.authToken',key); }, auth);
      page.on('pageerror', error => errors.push(String(error)));
      page.on('request', request => {
        const endpoint = new URL(request.url()).pathname;
        if (request.method() === 'POST' && /\/(player\/(play|pause)|scripts\/load)$/.test(endpoint)) test.clockRequests.push(endpoint);
        if (endpoint.endsWith('/segment-loop')) test.requests.push({ endpoint, method:request.method(),
          body:request.postData() ? request.postDataJSON() : null });
      });
      await page.goto(`${base}/#runtime`);
      const segment = id => page.locator(`[data-runtime-playback="${id}"] [data-route-segment]`);
      const inner = segment('clock'), outer = segment('external');
      // Loading the dashboard with both details closed is not polling their state.
      await inner.getByText('Bounded loop',{ exact:true }).waitFor();
      await delay(920); require(test.requests.length === 0, 'closed segments polled');
      await inner.getByText('Bounded loop',{ exact:true }).click();
      await inner.getByText('No bounded loop.', { exact:true }).waitFor();
      const load = inner.getByRole('button',{ name:'Load bound script on shared clock' });
      if (viewport.width === 1120) {
        await load.click();
        await inner.getByRole('button',{ name:'Play shared clock' }).waitFor();
        require(test.clockRequests.includes('/api/v1/scripts/load') && (await api('status')).durationSeconds === 90,
          'browser did not load clock from an empty Internal source');
        await api('scripts/load','POST',guard);
        test.trace.loadedInternalClockViaBrowser = true;
      } else require(!await load.isVisible(), 'load button shown even though shared clock was loaded');
      await api('player/seek','POST',{ positionSeconds:.6 });
      await inner.getByRole('button',{ name:'Loop current chapter' }).click();
      await inner.getByText('0.4–0.85 s. Loop enabled.',{ exact:true }).waitFor();
      require((await api('status')).positionSeconds === .4, 'chapter did not seek Internal clock to its start');
      const internalStart = internalWire.rows.length;
      await inner.getByRole('button',{ name:'Play shared clock' }).click();
      await inner.getByRole('button',{ name:'Pause shared clock' }).waitFor();
      await delay(650);
      const internalRows = internalWire.rows.slice(internalStart);
      require(internalRows.length >= 30 && internalRows.every(row => row.l0 !== null && row.l0 >= 2199 && row.l0 <= 6501), 'Internal browser loop sent invalid TCP values');
      test.trace.internalCount = internalRows.length;
      await inner.getByRole('button',{ name:'Pause shared clock' }).click();
      await inner.getByRole('button',{ name:'Play shared clock' }).waitFor();
      require(test.clockRequests.filter(r => r.endsWith('/player/play')).length === 1
        && test.clockRequests.filter(r => r.endsWith('/player/pause')).length === 1, 'no distinct browser clock commands');
      test.trace.playPauseViaBrowser = true;
      await inner.getByRole('button',{ name:'Clear segment' }).click();
      await inner.getByText('No bounded loop.',{ exact:true }).waitFor();
      const doc = await page.evaluate(() => ({ viewport: innerWidth, layout: document.documentElement.scrollWidth }));
      require(doc.layout <= doc.viewport, `open segment overflows the page: ${JSON.stringify(doc)}`);
      await inner.getByText('Bounded loop',{ exact:true }).click();
      const closed = test.requests.length;
      await delay(920);
      require(test.requests.length === closed, 'closed details kept polling');
      await outer.getByText('Bounded loop',{ exact:true }).click();
      await outer.getByText('No bounded loop.',{ exact:true }).waitFor();
      const hidden = test.requests.length;
      await page.evaluate(() => {
        Object.defineProperty(document, 'hidden', { configurable:true, get:() => true });
        document.dispatchEvent(new Event('visibilitychange'));
      });
      await delay(915);
      require(test.requests.length === hidden, 'background page polled segment state');
      await page.evaluate(() => {
        Reflect.deleteProperty(document,'hidden'); document.dispatchEvent(new Event('visibilitychange'));
      });
      await until(() => test.requests.length > hidden, 'foreground did not refresh segment state');
      const go = outer.getByRole('button',{ name:'Set segment' });
      await outer.getByLabel('Start (seconds)').fill('1.15'); await outer.getByLabel('End (seconds)').fill('0.35');
      const puts = () => test.requests.filter(x => x.method === 'PUT').length;
      const beforeInvalid = puts(); await go.click();
      require(puts() === beforeInvalid, 'reversed range was sent');
      await outer.getByLabel('Start (seconds)').fill('0.35'); await outer.getByLabel('End (seconds)').fill('1.15');
      const beforeSeek = remote.seeks.length;
      await go.click();
      await outer.getByText(/Waiting for remote position; output held/).waitFor({ timeout:3000 });
      require(remote.seeks.length === beforeSeek + 1 && remote.seeks.at(-1).target === .35 && !remote.seeks.at(-1).applied,
        'remote request did not take the held-path case');
      const quiet = externalWire.rows.length;
      await delay(280);
      require(externalWire.rows.length === quiet, 'HTTP success let unconfirmed frames through');
      remote.hold = false; moveRemote(.35);
      await until(() => externalWire.rows.length >= quiet + 8, 'no TCP after remote position report');
      // Browser polls every 800 ms; force a harmless close/open read to reliably sample a running lap.
      await outer.getByText('Bounded loop',{ exact:true }).click();
      await outer.getByText('Bounded loop',{ exact:true }).click();
      await outer.getByText(/Remote position confirmed/).waitFor({ timeout:4500 });
      const positive = externalWire.rows.slice(quiet);
      require(positive.every(row => row.l0 !== null && row.l0 >= 2399 && row.l0 <= 7601), 'confirmed route emitted outside bounds');
      remote.hold = true;
      await outer.getByText(/Seek was not confirmed; output held/).waitFor({ timeout:6500 });
      const faulted = externalWire.rows.length;
      remote.hold = false; moveRemote(.35);
      await delay(600);
      require(externalWire.rows.length === faulted, 'late remote position reopened a faulted segment');
      await outer.getByRole('button',{ name:'Clear segment' }).click();
      await outer.getByText('No bounded loop.',{ exact:true }).waitFor();
      await until(() => externalWire.rows.length > faulted, 'clear did not reopen non-segment playback');
      require(!errors.length && puts() === 2 && test.requests.filter(x => x.method === 'DELETE').length === 2,
        `unexpected commands or page errors: ${JSON.stringify(errors)}`);
      test.trace.externalConfirmedFrames = positive.length;
      test.trace.externalUnconfirmedFrames = 0;
      test.trace.lateAfterTimeoutFrames = 0;
      test.trace.pollsStopClosedAndHidden = true;
    } finally { await page.close(); }
  }
  report.result = 'pass';
} catch (error) { report.failure = String(error); }
finally {
  await browser?.close();
  for (const sock of sockets) sock.destroy();
  if (proc && proc.exitCode === null && proc.signalCode === null) {
    const ended = new Promise(resolve => proc.once('exit', resolve)); proc.kill('SIGTERM');
    await Promise.race([ended, delay(4000)]);
    if (proc.exitCode === null && proc.signalCode === null) { proc.kill('SIGKILL'); await ended; }
  }
  for (const host of hosts) if (host.listening) await close(host);
  fs.writeFileSync(output, JSON.stringify(report,null,2)+'\n');
  fs.rmSync(temp,{ recursive:true, force:true });
}
console.log(`${report.result}: ${output}`);
process.exitCode = report.result === 'pass' ? 0 : 1;
