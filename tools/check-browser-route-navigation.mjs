// Published Linux Server + real Chromium + TCP receiver. No mocked API or device.
import { spawn } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import fs from 'node:fs';
import { createRequire } from 'node:module';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const [dotnet, serverArg, outputArg] = process.argv.slice(2);
if (!dotnet || !serverArg || !outputArg) throw new Error('Usage: node tools/check-browser-route-navigation.mjs DOTNET SERVER_DLL REPORT');
const { chromium } = createRequire(new URL('../Source/MultiFunPlayer.Web/package.json', import.meta.url))('playwright');
const server = path.resolve(serverArg), binary = path.dirname(server), output = path.resolve(outputArg);
const fixture = fileURLToPath(new URL('ScriptNavigationParity/scenario.funscript', import.meta.url));
const sha = (file) => createHash('sha256').update(fs.readFileSync(file)).digest('hex');
const report = { result: 'fail', scope: 'real Chromium and Linux published API/TCP; no vendor or hardware', views: [],
  assemblySha256: Object.fromEntries(fs.readdirSync(binary).filter(x => /^MultiFunPlayer\..*\.dll$/.test(x)).map(x => [x, sha(path.join(binary,x))])),
  webIndexSha256: sha(path.join(binary, 'wwwroot/index.html')), fixtureSha256: sha(fixture), harnessSha256: sha(fileURLToPath(import.meta.url)) };
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'mfp-live-web-navigation-'));
const token = randomBytes(24).toString('hex');
const require = (condition, message) => { if (!condition) throw new Error(message); };
const listen = (server) => new Promise((ok, fail) => {
  server.once('error', fail);
  server.listen(0, '127.0.0.1', () => ok(server.address().port));
});
const close = server => new Promise(resolve => server.close(resolve));
const sockets = new Set(), frames = [];
const sink = net.createServer(sock => {
  sockets.add(sock);
  let pending = '';
  sock.setEncoding('ascii');
  sock.on('data', chunk => {
    const lines = (pending + chunk).split('\n');
    pending = lines.pop();
    for (const line of lines) frames.push(line);
  });
  sock.on('close', () => sockets.delete(sock));
  sock.on('error', () => {});
});
let proc, browser;
try {
  const reservation = net.createServer();
  const port = await listen(reservation);
  await close(reservation);
  const tcpPort = await listen(sink);
  const base = `http://127.0.0.1:${port}`;
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !/^(MFP_|ASPNETCORE_|TRIM_)/.test(key)));
  Object.assign(env, { ASPNETCORE_URLS: base, MFP_AUTH_TOKEN: token, MFP_TICK_HZ: '100', MFP_PLAYBACK_PROFILE: 'portable' });
  for (const name of ['config', 'scripts', 'keys', 'logs']) env[`MFP_${name.toUpperCase()}_ROOT`] = path.join(root, name);
  fs.mkdirSync(path.dirname(output), { recursive: true });
  const fd = fs.openSync(output.replace(/\.json$/, '') + '.server.log', 'w');
  try { proc = spawn(dotnet, [server], { env, cwd: binary, stdio: ['ignore', fd, fd] }); } finally { fs.closeSync(fd); }
  let live = false;
  for (let i = 0; i < 90 && !live; i++) {
    try { live = (await fetch(`${base}/health/live`, { signal: AbortSignal.timeout(400) })).ok; } catch {}
    if (!live) await delay(100);
  }
  require(live, 'Server failed to become live');
  async function api(endpoint, method = 'GET', body) {
    const response = await fetch(`${base}/api/v1/${endpoint}`, { method, signal: AbortSignal.timeout(5000),
      headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body) });
    require(response.ok, `${method} ${endpoint}: HTTP ${response.status}`);
    return response.json();
  }
  await api('device-axes/L0','PUT',{ minimum: 0, maximum: 1, interpolation: 'Linear', autoHomeEnabled: false });
  const route = { sourceId: 'clock', outputIds: ['wire'], scriptMatchMode: 'manual', scriptId: 'navigation.funscript', syncOnScriptResourceChanged: false };
  await api('media-sources','POST',{ id: 'clock', name: 'Isolated clock', kind: 'internal', endpoint: '' });
  const target = await api('output-targets','POST',{ id: 'wire', name: 'TCP fixture', protocol: 'tcp', endpoint: `127.0.0.1:${tcpPort}`, updateRateHz: 100 });
  require(target.connected, 'TCP target not connected');
  await api('scripts','POST',{ id: route.scriptId, content: fs.readFileSync(fixture, 'utf8') });
  await api('scripts/load','POST',{ name: 'guard.funscript', axis: 'L0', content: { actions: [{at: 0, pos: 5}, {at: 6500, pos: 5}] } });
  browser = await chromium.launch({ headless: true });
  for (const viewport of [{ width: 1120, height: 860 }, { width: 393, height: 727 }]) {
    await api('runtime/routes', 'PUT', { routes: [route] });
    await api('player/seek', 'POST', { positionSeconds: 0 });
    const page = await browser.newPage({ viewport });
    await page.addInitScript(key => { localStorage.setItem('mfp_lang','en'); localStorage.setItem('mfp.authToken',key); }, token);
    const errors = [], sent = [];
    page.on('pageerror', err => errors.push(String(err)));
    page.on('request', req => {
      if (req.url().endsWith('/api/v1/runtime/routes/clock/navigate')) sent.push(req.postDataJSON());
    });
    await page.goto(`${base}/#runtime`);
    const navSummary = page.getByText('Navigate script', { exact: true });
    await navSummary.waitFor();
    const initialWidth = await page.evaluate(() => document.documentElement.scrollWidth);
    await navSummary.click();
    const form = page.locator('[data-runtime-navigation="clock"]');
    const select = form.getByLabel('Navigation action');
    const go = form.getByRole('button', { name: 'Go to position' });
    async function submit(status, seconds) {
      const done = page.waitForResponse(r => r.url().endsWith('/api/v1/runtime/routes/clock/navigate'));
      await go.click();
      const response = await done;
      require(response.status() === status, `unexpected browser navigation HTTP ${response.status()}`);
      if (status === 200) require((await response.json()).positionSeconds === seconds, 'unexpected seek response');
      require((await api('status')).positionSeconds === seconds, 'seek or no-op not reflected in live Internal clock');
      return response.status();
    }
    await select.selectOption('bookmark-name');
    await form.getByLabel('Name', { exact: true }).fill('书签');
    const bookmark = await submit(200, 2.75);
    await select.selectOption('script-start');
    await form.getByLabel('Offset (seconds)').fill('.25');
    await form.getByLabel('Only when before target').check();
    const gated = await submit(404, 2.75);
    await select.selectOption('chapter-index');
    require(!await form.getByLabel('Name', { exact: true }).isVisible(), 'hidden selector remains visible');
    await form.getByLabel('Zero-based index').fill('0');
    const beforeWire = frames.length;
    const chapter = await submit(200, .8);
    const until = Date.now() + 6500;
    let matched = [];
    while (Date.now() < until) {
      matched = frames.slice(beforeWire).filter(line => /(?:^| )L02000I\d+(?: |$)/.test(line));
      if (matched.length >= 3) break;
      await delay(100);
    }
    require(matched.length >= 3, 'chapter seek did not reach expected TCP value');
    const sizes = await page.evaluate(() => ({
      viewport: window.innerWidth, document: document.documentElement.scrollWidth,
      offenders: [...document.querySelectorAll('body, body *')].filter(x => x.getBoundingClientRect().right > window.innerWidth + 2 || (x instanceof HTMLElement && x.scrollWidth > x.clientWidth + 2 && getComputedStyle(x).overflowX === 'visible'))
        .slice(0, 20).map(x => ({ tag: x.tagName, id: x.id, css: x.getAttribute('class'), right: x.getBoundingClientRect().right, scroll: x.scrollWidth, client: x.clientWidth }))
    }));
    require(sizes.document <= sizes.viewport, `runtime view overflows horizontally (before opening: ${initialWidth}): ${JSON.stringify(sizes)}`);
    await select.selectOption('script-start');
    await form.getByLabel('Offset (seconds)').fill('.25');
    await form.getByLabel('Only when before target').check();
    const scriptStart = await submit(200, 1.25);
    await api('runtime/routes','PUT',{ routes: [{...route, scriptId:null, scriptMatchMode:'global'}] });
    await form.getByText('Select a named script and connect a seekable media clock.').waitFor();
    require(await go.isDisabled(), 'navigation should disable after route loses script binding');
    require(sent.length === 4 && errors.length === 0, 'unexpected extra navigation request or browser error');
    report.views.push({ viewport, responses: [bookmark,gated,chapter,scriptStart], sent, chapterWireLines: matched.slice(0, 5), stoppedWhenUnbound:true });
    await page.close();
  }
  report.result = 'pass';
} catch (error) { report.failure = String(error); }
finally {
  await browser?.close();
  for (const sock of sockets) sock.destroy();
  if (sink.listening) await close(sink);
  if (proc && proc.exitCode === null && proc.signalCode === null) {
    const ended = new Promise(resolve => proc.once('exit', resolve));
    proc.kill('SIGTERM');
    await Promise.race([ended,delay(4000)]);
    if (proc.exitCode === null && proc.signalCode === null) { proc.kill('SIGKILL'); await ended; }
  }
  fs.writeFileSync(output, JSON.stringify(report, null, 2) + '\n');
  fs.rmSync(root, { recursive: true, force: true });
}
console.log(`${report.result}: ${output}`);
process.exitCode = report.result === 'pass' ? 0 : 1;
