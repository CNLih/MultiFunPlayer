// Usage: xvfb-run -a node tools/check-browser-playback-isolation.mjs DOTNET SERVER_DLL REPORT.json
// Requires the repository's Playwright Chromium and xdotool. No visibility APIs are faked.
import { execFileSync, spawn } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import fs from 'node:fs';
import { createRequire } from 'node:module';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const [dotnet, serverArg, outputArg] = process.argv.slice(2);
if (!dotnet || !serverArg || !outputArg) {
  throw new Error('Usage: xvfb-run -a node tools/check-browser-playback-isolation.mjs DOTNET SERVER_DLL REPORT.json');
}
const require = createRequire(new URL('../Source/MultiFunPlayer.Web/package.json', import.meta.url));
const { chromium } = require('playwright');
const serverPath = path.resolve(serverArg);
const output = path.resolve(outputArg);
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'mfp-browser-playback-'));
fs.mkdirSync(path.dirname(output), { recursive: true });
const result = {
  schemaVersion: 1, scope: 'isolated-native-linux-headful-chromium-real-routed-tcp',
  startedAtUtc: new Date().toISOString(), failures: [], phases: {},
};
const token = randomBytes(24).toString('hex');
const counters = ['coalescedFrames', 'failedFrames', 'supersededFrames', 'reconnects'];
const listen = (server) => new Promise((resolve, reject) => {
  server.once('error', reject);
  server.listen(0, '127.0.0.1', () => resolve(server.address().port));
});
const shutdown = (listener) => new Promise((resolve) => listener.close(resolve));
const sha = (filename) => createHash('sha256').update(fs.readFileSync(filename)).digest('hex');
const frames = [];
const peers = new Set();
let connections = 0, malformed = 0;
const listener = net.createServer((sock) => {
  connections++;
  peers.add(sock);
  sock.on('close', () => peers.delete(sock));
  sock.on('error', (e) => result.failures.push(`TCP receiver: ${e.message}`));
  let pending = '';
  sock.setEncoding('ascii');
  sock.on('data', (data) => {
    const now = performance.now();
    const lines = (pending + data).split('\n');
    pending = lines.pop();
    if (pending.length > 4096) {
      malformed++;
      sock.destroy();
      return;
    }
    for (const line of lines) {
      const l0 = line.trim().split(/\s+/).filter((field) => /^L0\d{4}(?:I\d+)?$/.test(field));
      if (l0.length !== 1) malformed++;
      else frames.push({ now, value: Number(l0[0].slice(2, 6)), line });
    }
  });
});
let processHandle, browser, playOrigin;
try {
  const probe = net.createServer();
  const port = await listen(probe);
  await shutdown(probe);
  const wirePort = await listen(listener);
  const url = `http://127.0.0.1:${port}`;
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !/^(MFP_|TRIM_)/.test(key)));
  Object.assign(env, {
    ASPNETCORE_URLS: url, MFP_AUTH_TOKEN: token, MFP_TICK_HZ: '100', MFP_PLAYBACK_PROFILE: 'portable',
  });
  for (const name of ['config', 'scripts', 'keys', 'logs']) env[`MFP_${name.toUpperCase()}_ROOT`] = path.join(root, name);
  result.assemblySha256 = Object.fromEntries(fs.readdirSync(path.dirname(serverPath))
    .filter((name) => /^MultiFunPlayer\..*\.dll$/.test(name))
    .map((name) => [name, sha(path.join(path.dirname(serverPath), name))]));
  const site = path.join(path.dirname(serverPath), 'wwwroot');
  result.webSha256 = Object.fromEntries(['index.html', ...fs.readdirSync(path.join(site, 'assets'))
    .filter((name) => /\.(js|css)$/.test(name)).sort().map((name) => `assets/${name}`)]
    .map((name) => [name, sha(path.join(site, name))]));
  result.harnessSha256 = sha(fileURLToPath(import.meta.url));
  const log = fs.openSync(output.replace(/\.json$/, '') + '.server.log', 'w');
  try {
    processHandle = spawn(dotnet, [serverPath], { env, cwd: path.dirname(serverPath), stdio: ['ignore', log, log] });
    processHandle.on('error', (error) => result.failures.push(`Server process: ${error.message}`));
  } finally { fs.closeSync(log); }
  let live = false;
  for (let i = 0; i < 120 && !live; i++) {
    try { live = (await fetch(`${url}/health/live`, { signal: AbortSignal.timeout(500) })).ok; } catch {}
    if (!live) await delay(100);
  }
  if (!live) throw new Error('Server did not become live');
  async function api(endpoint, method = 'GET', payload) {
    const response = await fetch(`${url}/api/v1/${endpoint}`, {
      method, signal: AbortSignal.timeout(5000), headers: {
        Authorization: `Bearer ${token}`, 'Content-Type': 'application/json',
      }, body: payload === undefined ? undefined : JSON.stringify(payload),
    });
    if (!response.ok) throw new Error(`${method} ${endpoint}: HTTP ${response.status}`);
    return response.json();
  }
  await api('device-axes/L0', 'PUT', { minimum: 0, maximum: 1, interpolation: 'Linear' });
  const target = await api('output-targets', 'POST', {
    id: 'browser-wire', name: 'Browser isolation TCP', protocol: 'tcp', endpoint: `127.0.0.1:${wirePort}`,
    enabled: true, autoConnect: true, updateRateHz: 100,
  });
  const source = await api('media-sources', 'POST', {
    id: 'browser-internal', name: 'Browser isolation clock', kind: 'internal', endpoint: '', enabled: true, autoConnect: true,
  });
  const actions = Array.from({ length: 46 }, (_, i) => ({ at: i * 4000, pos: i % 2 === 0 ? 20 : 80 }));
  const script = JSON.stringify({ actions });
  const uploaded = await api('scripts', 'POST', { id: 'browser-route.funscript', content: script });
  const route = { sourceId: source.id, outputIds: [target.id], scriptId: 'browser-route.funscript',
    scriptMatchMode: 'manual', loopEnabled: false };
  if (!source.connected || source.kind !== 'internal' || !target.connected || uploaded.id !== route.scriptId) {
    throw new Error('Source, output or fixture did not initialize');
  }
  result.fixtureSha256 = createHash('sha256').update(script).digest('hex');
  await api('runtime/routes', 'PUT', { routes: [route] });
  async function verifyBinding() {
    const actual = await api('runtime/routes');
    if (actual.length !== 1 || Object.entries(route).some(([k, v]) => JSON.stringify(actual[0][k]) !== JSON.stringify(v))) {
      throw new Error('Runtime route changed or was not installed');
    }
    return actual;
  }
  result.startupRoutes = await verifyBinding();
  const guard = 'browser-clock-guard.funscript';
  await api('scripts/load', 'POST', { name: guard, axis: 'L0', content: { actions: [{ at: 0, pos: 5 }, { at: 180000, pos: 5 }] } });
  const playBefore = performance.now();
  await api('player/play', 'POST', {});
  const playAfter = performance.now();
  const origin = playOrigin = (playBefore + playAfter) / 2;
  result.playRoundTripMs = playAfter - playBefore;
  if (result.playRoundTripMs > 40) throw new Error('Play clock anchor exceeded 40 ms request bracket');
  function measure(start, end) {
    const chosen = frames.filter(({ now }) => now >= start && now < end);
    const gaps = chosen.slice(1).map(({ now }, i) => now - chosen[i].now);
    const expected = (now) => {
      const fraction = ((now - origin) % 8000) / 4000;
      return Math.round(9999 * (0.2 + 0.6 * (fraction <= 1 ? fraction : 2 - fraction)));
    };
    return {
      seconds: (end - start) / 1000, frames: chosen.length,
      maxGapMs: gaps.length ? Math.max(...gaps) : null,
      maxFixtureDeviationTCodeUnits: chosen.length ? Math.max(...chosen.map(({ now, value }) => Math.abs(value - expected(now)))) : null,
      observedHz: chosen.length > 1 ? 1000 * (chosen.length - 1) / (chosen.at(-1).now - chosen[0].now) : null,
    };
  }
  function validate(label, stats) {
    if (stats.observedHz === null || Math.abs(stats.observedHz - 100) > 1 || stats.frames < stats.seconds * 99) {
      result.failures.push(`${label}: insufficient TCP playback cadence`);
    }
    if (stats.maxGapMs === null || stats.maxGapMs > 100) result.failures.push(`${label}: TCP gap exceeds 100 ms`);
    // Includes receiver scheduling noise and clock request-bracket uncertainty;
    // no post-hoc time shift or dropped frames is used.
    if (stats.maxFixtureDeviationTCodeUnits === null || stats.maxFixtureDeviationTCodeUnits > 150) {
      result.failures.push(`${label}: deviation from the wall-clock fixture exceeds 150 TCode units`);
    }
  }
  async function phase(name, verify = async () => ({})) {
    const before = await verify();
    const start = performance.now();
    await delay(6000);
    const end = performance.now();
    const after = await verify();
    const state = await api('status');
    if (state.state.toLowerCase() !== 'playing' || state.script !== guard) throw new Error(`${name}: guard clock stopped`);
    const stats = measure(start, end);
    result.phases[name] = { before, after, ...stats, windowStartMs: start - origin, windowEndMs: end - origin,
      finalServerPositionSeconds: state.positionSeconds };
    validate(name, stats);
  }
  await delay(8000);
  const continuousStart = performance.now();
  await phase('browser-not-open');
  // Launch Chromium directly. Attaching Playwright to each tab automatically
  // enables focus emulation and can keep a covered tab logically visible.
  const chromiumEnv = { ...process.env };
  delete chromiumEnv.WAYLAND_DISPLAY;
  const profile = path.join(root, 'chromium');
  browser = spawn(chromium.executablePath(), ['--ozone-platform=x11', '--remote-debugging-port=0',
    `--user-data-dir=${profile}`, '--no-first-run', '--no-default-browser-check',
    '--disable-background-networking', '--disable-dev-shm-usage', '--no-sandbox', url],
    { env: chromiumEnv, stdio: 'ignore' });
  browser.on('error', (error) => result.failures.push(`Chromium process: ${error.message}`));
  const debugFile = path.join(profile, 'DevToolsActivePort');
  for (let i = 0; i < 100 && !fs.existsSync(debugFile); i++) await delay(100);
  if (!fs.existsSync(debugFile)) throw new Error('Chromium DevTools port did not open');
  const debugUrl = `http://127.0.0.1:${fs.readFileSync(debugFile, 'utf8').split('\n')[0]}`;
  const debug = (endpoint) => fetch(`${debugUrl}${endpoint}`, { signal: AbortSignal.timeout(2000) }).then((response) => response.json());
  result.browserVersion = (await debug('/json/version')).Browser;
  let page;
  for (let i = 0; i < 50 && !page; i++) {
    page = (await debug('/json/list')).find((target) => target.type === 'page' && target.url === `${url}/`);
    if (!page) await delay(100);
  }
  if (!page) throw new Error('Normal Chromium window did not open the isolated Web UI');
  const cdp = new WebSocket(page.webSocketDebuggerUrl);
  await new Promise((resolve, reject) => {
    const timeout = setTimeout(() => reject(new Error('DevTools WebSocket connection timeout')), 4000);
    cdp.addEventListener('open', () => { clearTimeout(timeout); resolve(); }, { once: true });
    cdp.addEventListener('error', () => { clearTimeout(timeout); reject(new Error('DevTools WebSocket connection failed')); }, { once: true });
  });
  const pending = new Map(), stateStreams = new Set();
  let nextId = 0, receivedFrames = 0, streamClosed = false;
  cdp.addEventListener('message', ({ data }) => {
    const message = JSON.parse(data);
    if (pending.has(message.id)) {
      const { resolve, reject, timeout } = pending.get(message.id);
      pending.delete(message.id);
      clearTimeout(timeout);
      if (message.error) reject(new Error(message.error.message));
      else resolve(message.result);
    }
    const params = message.params;
    if (message.method === 'Network.webSocketCreated' && new URL(params.url).host === new URL(url).host
        && new URL(params.url).pathname === '/hubs/state') stateStreams.add(params.requestId);
    if (message.method === 'Network.webSocketFrameReceived' && stateStreams.has(params.requestId)) receivedFrames++;
    if (message.method === 'Network.webSocketClosed' && stateStreams.has(params.requestId)) streamClosed = true;
  });
  const send = (method, params) => new Promise((resolve, reject) => {
    const id = ++nextId;
    const timeout = setTimeout(() => { pending.delete(id); reject(new Error(`DevTools timeout: ${method}`)); }, 5000);
    pending.set(id, { resolve, reject, timeout });
    cdp.send(JSON.stringify({ id, method, params }));
  });
  const evaluate = async (expression) => {
    const response = await send('Runtime.evaluate', { expression, returnByValue: true });
    if (response.exceptionDetails) throw new Error(`Page evaluation failed: ${response.exceptionDetails.text}`);
    return response.result.value;
  };
  await send('Network.enable');
  let authenticated = false;
  for (let i = 0; i < 50 && !authenticated; i++) {
    authenticated = await evaluate(`(() => {
      const input = document.querySelector('#auth-access-token');
      if (!input) return false;
      input.value = ${JSON.stringify(token)};
      document.querySelector('[data-auth-mode="connect"]').click();
      return true;
    })()`);
    if (!authenticated) await delay(100);
  }
  if (!authenticated) throw new Error('Web UI did not offer its normal access-token form');
  for (let i = 0; i < 50 && !receivedFrames; i++) await delay(100);
  if (!receivedFrames) throw new Error('Authenticated browser did not receive real WebSocket state frames');
  const browserState = (expected) => async () => {
    const visibility = await evaluate('document.visibilityState');
    if (visibility !== expected || streamClosed !== (expected === 'hidden')) {
      throw new Error(`Expected ${expected} with matching state stream lifecycle, got ${visibility}/closed=${streamClosed}`);
    }
    return { visibility, stateFrames: receivedFrames, streamClosed };
  };
  await phase('foreground-tab', browserState('visible'));
  const xdo = (...args) => execFileSync('xdotool', args, { encoding: 'utf8', timeout: 5000 }).trim();
  const windows = xdo('search', '--onlyvisible', '--class', 'chromium').split(/\s+/);
  if (windows.length !== 1) throw new Error(`Expected exactly one Chromium playback window, found ${windows.length}`);
  xdo('windowfocus', windows[0]);
  xdo('key', '--clearmodifiers', 'ctrl+t');
  let backgroundVisibility;
  for (let i = 0; i < 25; i++) {
    backgroundVisibility = await evaluate('document.visibilityState');
    if (backgroundVisibility === 'hidden' && streamClosed) break;
    await delay(200);
  }
  if (backgroundVisibility !== 'hidden') throw new Error(`Covering tab did not hide the playback page: ${backgroundVisibility}`);
  await phase('background-tab', browserState('hidden'));
  const browserExited = new Promise((resolve) => browser.once('exit', resolve));
  xdo('key', '--clearmodifiers', 'ctrl+shift+w');
  await Promise.race([browserExited, delay(5000, undefined, { ref: false })]);
  if (browser.exitCode !== 0) throw new Error('Chromium did not close using its normal browser window action');
  cdp.close();
  browser = undefined;
  await phase('browser-closed', async () => ({ browserProcessExited: true }));
  const continuousEnd = performance.now();
  result.continuous = { ...measure(continuousStart, continuousEnd), windowStartMs: continuousStart - origin,
    windowEndMs: continuousEnd - origin };
  validate('continuous including browser transitions', result.continuous);
  result.finalRoutes = await verifyBinding();
  result.tcpConnections = connections;
  result.malformedTcpFrames = malformed;
  const [final] = await api('output-targets');
  result.finalCounters = Object.fromEntries(counters.map((field) => [field, final[field]]));
  if (connections !== 1 || malformed || !final.connected || counters.some((field) => final[field] !== 0)) {
    result.failures.push('TCP connection or server output counters were not clean');
  }
} catch (error) {
  result.failures.push(error.message);
} finally {
  if (browser?.pid && browser.exitCode === null && browser.signalCode === null) {
    const exited = new Promise((resolve) => browser.once('exit', resolve));
    browser.kill('SIGTERM');
    await Promise.race([exited, delay(5000, undefined, { ref: false })]);
    if (browser.exitCode === null && browser.signalCode === null) { browser.kill('SIGKILL'); await exited; }
  }
  if (processHandle?.pid) {
    const exited = new Promise((resolve) => processHandle.once('exit', resolve));
    if (processHandle.exitCode === null && processHandle.signalCode === null) {
      processHandle.kill('SIGINT');
      await Promise.race([exited, delay(5000, undefined, { ref: false })]);
    }
    if (processHandle.exitCode !== 0) {
      result.failures.push('Server did not shut down gracefully');
      if (processHandle.exitCode === null && processHandle.signalCode === null) {
        processHandle.kill('SIGKILL');
        await exited;
      }
    }
  }
  for (const sock of peers) sock.destroy();
  if (listener.listening) await shutdown(listener);
  fs.rmSync(root, { recursive: true, force: true });
  if (playOrigin !== undefined) {
    const trace = output.replace(/\.json$/, '') + '.wire.jsonl';
    fs.writeFileSync(trace, frames.map(({ now, line }) => JSON.stringify({ receiveMsSincePlay: now - playOrigin, line })).join('\n') + '\n');
    result.wireTrace = { file: path.basename(trace), sha256: sha(trace), timestampBasis: 'receive-chunk-monotonic' };
  }
  result.endedAtUtc = new Date().toISOString();
  result.result = result.failures.length ? 'fail' : 'pass';
  fs.writeFileSync(output, JSON.stringify(result, null, 2) + '\n');
  console.log(`${result.result}: ${output}`);
  process.exitCode = result.failures.length ? 1 : 0;
}
