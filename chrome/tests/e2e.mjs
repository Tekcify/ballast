// End-to-end check: loads the extension unpacked into a real Chromium, opens
// pages that are idle, heavy and leaking, then drives the panel over the
// DevTools protocol. Not part of `npm test` because it needs a browser:
//
//   CHROME=/path/to/chrome OUT=/tmp/shots node tests/e2e.mjs
//
// Branded Google Chrome 137+ ignores --load-extension, so point CHROME at
// Chromium or Chrome for Testing.

import { spawn } from 'node:child_process';
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync, existsSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const CHROME = process.env.CHROME;
const OUT = process.env.OUT ?? mkdtempSync(join(tmpdir(), 'ballast-shots-'));
const LEAK_WAIT_MS = Number(process.env.LEAK_WAIT_MS ?? 240_000);
// EXT points at another copy, such as the release zip unpacked somewhere.
const EXT = process.env.EXT ? resolve(process.env.EXT) : resolve(dirname(fileURLToPath(import.meta.url)), '..');
if (!CHROME) throw new Error('Set CHROME to a Chromium or Chrome for Testing binary');
mkdirSync(OUT, { recursive: true });

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const results = [];
function check(name, ok, detail = '') {
  results.push({ name, ok, detail });
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? `  (${detail})` : ''}`);
}

// MARK: Pages: an idle one, one holding a fixed block, one that keeps growing

const server = createServer((req, res) => {
  const url = new URL(req.url, 'http://x');
  const title = url.searchParams.get('title') ?? 'Page';
  let script = '';
  if (url.pathname === '/heavy') {
    script = `window.hold = []; for (let i = 0; i < ${Number(url.searchParams.get('mb'))}; i++) { const a = new Uint8Array(1 << 20); a.fill(i % 255 + 1); hold.push(a); }`;
  } else if (url.pathname === '/leak') {
    script = `window.hold = []; setInterval(() => { if (hold.length >= 360) return; for (let i = 0; i < 6; i++) { const a = new Uint8Array(1 << 20); a.fill(7); hold.push(a); } }, 5000);`;
  }
  res.writeHead(200, { 'content-type': 'text/html' });
  res.end(`<!doctype html><title>${title}</title><h1>${title}</h1><script>${script}</script>`);
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const port = server.address().port;

// MARK: Browser

const profile = mkdtempSync(join(tmpdir(), 'ballast-profile-'));
const browser = spawn(CHROME, [
  '--headless=new', '--no-sandbox', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
  `--user-data-dir=${profile}`, '--remote-debugging-port=0',
  `--disable-extensions-except=${EXT}`, `--load-extension=${EXT}`,
  `--host-resolver-rules=MAP *.test 127.0.0.1`, ...(process.env.EXTRA_FLAGS ? process.env.EXTRA_FLAGS.split(' ') : []), 'about:blank',
], { stdio: ['ignore', 'ignore', 'pipe'] });
let stderr = '';
browser.stderr.on('data', (d) => { stderr += d; });
// Never leave a browser behind, even when the run is interrupted.
for (const signal of ['SIGINT', 'SIGTERM']) {
  process.on(signal, () => {
    browser.kill('SIGKILL');
    process.exit(130);
  });
}

let wsPath = null;
for (let i = 0; i < 100 && !wsPath; i++) {
  await sleep(100);
  const file = join(profile, 'DevToolsActivePort');
  if (existsSync(file)) {
    const [p, path] = readFileSync(file, 'utf8').trim().split('\n');
    if (path) wsPath = `ws://127.0.0.1:${p}${path}`;
  }
}
if (!wsPath) throw new Error(`Chromium did not start:\n${stderr.slice(-2000)}`);

const ws = new WebSocket(wsPath);
await new Promise((r, j) => { ws.onopen = r; ws.onerror = j; });
let seq = 0;
const pending = new Map();
const errors = [];
ws.onmessage = (event) => {
  const msg = JSON.parse(event.data);
  if (msg.id && pending.has(msg.id)) {
    const { resolve: ok, reject } = pending.get(msg.id);
    pending.delete(msg.id);
    if (msg.error) reject(new Error(`${msg.error.message}`));
    else ok(msg.result);
  } else if (msg.method === 'Runtime.exceptionThrown') {
    errors.push(msg.params.exceptionDetails.exception?.description ?? msg.params.exceptionDetails.text);
  } else if (msg.method === 'Runtime.consoleAPICalled' && msg.params.type === 'error') {
    errors.push(msg.params.args.map((a) => a.value ?? a.description).join(' '));
  }
};
function send(method, params = {}, sessionId, timeoutMs = 30_000) {
  const id = ++seq;
  ws.send(JSON.stringify({ id, method, params, sessionId }));
  return new Promise((ok, reject) => {
    const timer = setTimeout(() => {
      pending.delete(id);
      reject(new Error(`${method} got no answer in ${timeoutMs} ms`));
    }, timeoutMs);
    pending.set(id, {
      resolve: (v) => { clearTimeout(timer); ok(v); },
      reject: (e) => { clearTimeout(timer); reject(e); },
    });
  });
}
async function evaluate(sessionId, expression) {
  const r = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }, sessionId);
  if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description ?? r.exceptionDetails.text);
  return r.result.value;
}
async function attach(targetId) {
  const { sessionId } = await send('Target.attachToTarget', { targetId, flatten: true });
  await send('Runtime.enable', {}, sessionId);
  return sessionId;
}
async function openTab(url) {
  const { targetId } = await send('Target.createTarget', { url });
  return targetId;
}
async function showView(sessionId, view) {
  await evaluate(sessionId, view === 'list'
    ? `document.getElementById('list-section').scrollIntoView({ block: 'start' })`
    : `document.getElementById('deck').scrollTop = 0`);
  await sleep(400);
}
async function shot(sessionId, name) {
  const { data } = await send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true }, sessionId);
  writeFileSync(join(OUT, name), Buffer.from(data, 'base64'));
}

let exitCode = 0;
try {
  // The service worker is the extension's own target.
  let worker = null;
  for (let i = 0; i < 50 && !worker; i++) {
    const { targetInfos } = await send('Target.getTargets');
    worker = targetInfos.find((t) => t.type === 'service_worker' && t.url.endsWith('/src/background.js'));
    if (!worker) await sleep(200);
  }
  check('extension loads and its service worker starts', !!worker, worker?.url);
  if (!worker) throw new Error(`no service worker; Chromium said:\n${stderr.slice(-3000)}`);
  const extId = new URL(worker.url).host;
  await attach(worker.targetId); // so its uncaught errors are collected

  // The panel, opened as a page at popup width. Every chrome.* check runs here:
  // extension pages get the same APIs as the service worker.
  const panelTarget = await openTab(`chrome-extension://${extId}/src/popup/popup.html`);
  const panel = await attach(panelTarget);
  await send('Page.enable', {}, panel);
  await send('Emulation.setDeviceMetricsOverride', { width: 428, height: 600, deviceScaleFactor: 2, mobile: false }, panel);
  await sleep(1000);

  const channelInfo = await evaluate(panel, `({ processes: typeof chrome.processes, ua: navigator.userAgent })`);
  check('chrome.processes is available on this build', channelInfo.processes === 'object', channelInfo.ua);

  // Thresholds low enough for a short run: 250 MB counts as heavy.
  await evaluate(panel, `chrome.storage.local.set({ prefs: { idleMinutes: 20, heavyMB: 250, growthMBPerMinute: 30, headsUp: true, badge: 'chrome', ignored: [] } })`);

  const base = (host, path) => `http://${host}.test:${port}${path}`;
  await openTab(base('alpha', '/page?title=Alpha%20docs'));
  await openTab(base('beta', '/heavy?mb=260&title=Beta%20heavy'));
  await openTab(base('gamma', '/leak?title=Gamma%20leaky'));
  await openTab(base('delta', '/page?title=Delta%20notes'));
  await sleep(4000);
  await send('Target.activateTarget', { targetId: panelTarget });
  const reloadedAt = Date.now();
  await send('Page.reload', {}, panel);
  let firstData = null;
  while (Date.now() - reloadedAt < 15_000 && firstData == null) {
    await sleep(100);
    const rows = await evaluate(panel, `document.querySelectorAll('#list .row').length`).catch(() => 0);
    if (rows > 0) firstData = Date.now() - reloadedAt;
  }
  check('panel shows every process soon after opening', firstData != null && firstData < 5000, `${firstData} ms from reload to first rows`);
  await sleep(1500);

  const view = () => evaluate(panel, `(() => ({
    hero: document.getElementById('hero-value').textContent,
    caption: document.getElementById('hero-caption').textContent,
    pressure: document.getElementById('pressure-label').textContent,
    moves: [...document.querySelectorAll('#moves .move h3')].map((n) => n.textContent),
    rows: [...document.querySelectorAll('#list .row')].map((r) => r.querySelector('.row-title').textContent + ' | ' + r.querySelector('.row-mem').textContent),
    notice: !document.getElementById('mode-notice').hidden,
    foot: document.getElementById('foot').textContent,
  }))()`);

  let v = await view();
  console.log(JSON.stringify(v, null, 2));
  check('hero shows Chrome total', /GB|MB/.test(v.hero), `${v.hero} · ${v.caption}`);
  check('every process is listed', v.rows.length >= 8, `${v.rows.length} rows`);
  const toolbarRow = await evaluate(panel, `(() => {
    const row = [...document.querySelectorAll('#list .row')].find((r) => r.querySelector('.row-title').textContent === "Chrome's toolbar");
    if (!row) return 'no toolbar renderer on this build';
    row.querySelector('.row-main').click();
    return new Promise((r) => setTimeout(() => { const ends = row.querySelectorAll('.row-detail .btn-danger').length; row.querySelector('.row-main').click(); r(ends === 0 ? 'protected' : 'endable'); }, 600));
  })()`);
  check("Chrome's own toolbar renderer cannot be ended", toolbarRow !== 'endable', toolbarRow);
  check('rows for each test tab', ['Alpha docs', 'Beta heavy', 'Gamma leaky', 'Delta notes'].every((t) => v.rows.some((r) => r.startsWith(t))));
  check('heavy tab is the move', v.moves.includes('beta.test is hogging RAM'), v.moves.join(' / '));
  check('stable-channel notice hidden when processes are available', !v.notice);
  // Headless Chrome follows the OS theme, so the "light" shots name it outright.
  await send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, panel);
  await sleep(500);
  await showView(panel, 'moves');
  await shot(panel, 'panel-light.png');
  await showView(panel, 'list');
  await shot(panel, 'panel-list-light.png');

  await send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'dark' }] }, panel);
  await sleep(500);
  await shot(panel, 'panel-list-dark.png');
  await showView(panel, 'moves');
  await shot(panel, 'panel-dark.png');
  await send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }, panel);
  await showView(panel, 'list');

  // Expand a row and screenshot the detail.
  await evaluate(panel, `(() => { const row = [...document.querySelectorAll('#list .row')].find((r) => r.querySelector('.row-title').textContent === 'Delta notes'); row.querySelector('.row-main').click(); row.scrollIntoView({ block: 'start' }); })()`);
  await sleep(600);
  await shot(panel, 'panel-expanded.png');

  const badge = await evaluate(panel, `chrome.action.getBadgeText({})`);
  check('toolbar badge shows Chrome memory', /^\d+(\.\d)?[GM]$/.test(badge), badge);

  // Make room on the heavy tab: the tab stays, its renderer goes.
  const before = await evaluate(panel, `(async () => {
    const [tab] = await chrome.tabs.query({ title: 'Beta heavy' });
    return { tabId: tab.id, pid: await chrome.processes.getProcessIdForTab(tab.id) };
  })()`);
  await evaluate(panel, `document.getElementById('toast').textContent = ''`);
  const clickedAt = Date.now();
  // Make room asks first, like the Mac app's "Quit 3 · 9.6 GB" confirmation.
  await evaluate(panel, `document.getElementById('make-room').click()`);
  await sleep(500);
  const confirmText = await evaluate(panel, `document.getElementById('room-confirm').hidden ? '' : document.getElementById('room-go').textContent`);
  check('Make room asks before discarding', /^Discard 1/.test(confirmText), confirmText);
  await evaluate(panel, `document.getElementById('room-go').click()`);
  let roomToast = '';
  while (Date.now() - clickedAt < 20_000 && !roomToast) {
    await sleep(250);
    roomToast = await evaluate(panel, `document.getElementById('toast').textContent`);
  }
  const roomMs = Date.now() - clickedAt;
  const after = await evaluate(panel, `(async () => {
    const tab = await chrome.tabs.get(${before.tabId});
    const info = await chrome.processes.getProcessInfo(${before.pid}, false);
    return { discarded: tab.discarded, processAlive: !!info[${before.pid}] };
  })()`);
  check('Make room discards the tab and keeps it in the strip', after.discarded === true);
  check("the tab's renderer is gone, ended by Ballast if Chrome kept it", after.processAlive === false);
  check('Make room reports what came back', /^Made room/.test(roomToast), `${roomToast} (${roomMs} ms)`);
  // Chrome caps a popup at 600 px; with a toast showing the panel must still fit.
  const height = await evaluate(panel, `document.documentElement.scrollHeight`);
  check('the popup fits in 600 px with a toast showing', height <= 600, `${height} px`);
  await showView(panel, 'moves');
  await shot(panel, 'panel-after-make-room.png');
  await showView(panel, 'list');

  // End process needs two clicks, then the renderer is gone.
  const alpha = await evaluate(panel, `(async () => {
    const [tab] = await chrome.tabs.query({ title: 'Alpha docs' });
    return { tabId: tab.id, pid: await chrome.processes.getProcessIdForTab(tab.id) };
  })()`);
  const openAlpha = `[...document.querySelectorAll('#list .row')].find((r) => r.querySelector('.row-title').textContent === 'Alpha docs')`;
  await evaluate(panel, `${openAlpha}.querySelector('.row-main').click()`);
  await sleep(500);
  await evaluate(panel, `${openAlpha}.querySelector('.row-detail .btn-danger').click()`);
  await sleep(300);
  const armedLabel = await evaluate(panel, `${openAlpha}.querySelector('.row-detail .btn-danger').textContent`);
  const stillAliveAfterOneClick = await evaluate(panel, `chrome.processes.getProcessInfo(${alpha.pid}, false).then((i) => !!i[${alpha.pid}])`);
  check('first click on End only arms it', armedLabel === 'End it?' && stillAliveAfterOneClick, armedLabel);
  await shot(panel, 'panel-end-armed.png');
  await evaluate(panel, `${openAlpha}.querySelector('.row-detail .btn-danger').click()`);
  await sleep(1500);
  const alphaGone = await evaluate(panel, `chrome.processes.getProcessInfo(${alpha.pid}, false).then((i) => !i[${alpha.pid}])`);
  const toastAfterEnd = await evaluate(panel, `document.getElementById('toast').textContent`);
  check('second click ends the process and says so', alphaGone && /got force quit/.test(toastAfterEnd), toastAfterEnd);

  // Identity guard: a stale row whose OS pid no longer matches is refused.
  const guard = await evaluate(panel, `(async () => {
    const { endProcess } = await import('/src/chrome.js');
    const [tab] = await chrome.tabs.query({ title: 'Delta notes' });
    const id = await chrome.processes.getProcessIdForTab(tab.id);
    const info = (await chrome.processes.getProcessInfo(id, false))[id];
    const stale = { processId: id, osProcessId: info.osProcessId + 1, type: info.type, canEnd: true };
    const r = await endProcess(stale);
    const alive = !!(await chrome.processes.getProcessInfo(id, false))[id];
    return { ...r, alive };
  })()`);
  check('a stale process row is refused, not ended', guard.ok === false && guard.reason === 'changed' && guard.alive, JSON.stringify(guard));

  // Tab mode, as on Chrome stable: hide chrome.processes before the page runs.
  const stableTarget = await openTab('about:blank');
  const stable = await attach(stableTarget);
  await send('Page.enable', {}, stable);
  await send('Emulation.setDeviceMetricsOverride', { width: 428, height: 600, deviceScaleFactor: 2, mobile: false }, stable);
  await send('Page.addScriptToEvaluateOnNewDocument', { source: `try { Object.defineProperty(chrome, 'processes', { value: undefined, configurable: true }); } catch (e) {}` }, stable);
  await send('Page.navigate', { url: `chrome-extension://${extId}/src/popup/popup.html` }, stable);
  await sleep(3000);
  const sv = await evaluate(stable, `(() => ({
    processes: typeof chrome.processes,
    title: document.getElementById('list-title').textContent,
    notice: !document.getElementById('mode-notice').hidden,
    hero: document.getElementById('hero-value').textContent,
    rows: document.querySelectorAll('#list .row').length,
  }))()`);
  check('without chrome.processes the panel falls back to tabs', sv.processes === 'undefined' && sv.title === 'Tabs' && sv.notice, JSON.stringify(sv));
  await shot(stable, 'panel-tabs-mode.png');
  await send('Target.closeTarget', { targetId: stableTarget });
  // Back to the panel: a background tab gets throttled timers, a popup never does.
  await send('Target.activateTarget', { targetId: panelTarget });

  // Leak detection runs in the service worker at one sample per 30 seconds.
  const leakKey = await evaluate(panel, `(async () => {
    const [tab] = await chrome.tabs.query({ title: 'Gamma leaky' });
    const id = await chrome.processes.getProcessIdForTab(tab.id);
    return 'p:' + id + ':' + (await chrome.processes.getProcessInfo(id, false))[id].osProcessId;
  })()`);
  const deadline = Date.now() + LEAK_WAIT_MS;
  let leakMove = null;
  let samples = 0;
  while (Date.now() < deadline && !leakMove) {
    await sleep(15_000);
    samples = await evaluate(panel, `chrome.storage.session.get('growth').then(({ growth }) => (growth?.['${leakKey}'] ?? []).length)`);
    v = await view();
    leakMove = v.moves.find((m) => m === 'gamma.test keeps growing, kinda sus');
    console.log(`  … ${samples} growth samples for the leaky tab; moves: ${v.moves.join(' / ')}`);
  }
  check('a steadily growing tab is flagged as a leak', !!leakMove, `${samples} samples`);
  await showView(panel, 'moves');
  await shot(panel, 'panel-leak.png');

  if (leakMove) {
    // Never suggest, then Undo from the toast.
    const leakCard = `[...document.querySelectorAll('#moves .move')].find((m) => m.querySelector('h3')?.textContent === 'gamma.test keeps growing, kinda sus')`;
    // Never suggest lives in the right-click menu, as in the Mac app.
    await evaluate(panel, `${leakCard}.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 120, clientY: 200 }))`);
    await sleep(300);
    const menuItems = await evaluate(panel, `[...document.querySelectorAll('#menu button')].map((b) => b.textContent)`);
    check('right-click opens the row menu', menuItems.includes('Never suggest this'), menuItems.join(' / '));
    await evaluate(panel, `[...document.querySelectorAll('#menu button')].find((b) => b.textContent === 'Never suggest this').click()`);
    await sleep(1200);
    const ignored = await evaluate(panel, `chrome.storage.local.get('prefs').then(({ prefs }) => prefs.ignored)`);
    const hiddenAfterIgnore = !(await view()).moves.includes(leakMove);
    check('Never suggest hides it and remembers the site', hiddenAfterIgnore && ignored.includes('gamma.test'), JSON.stringify(ignored));
    await evaluate(panel, `document.querySelector('#toast button').click()`);
    await sleep(1200);
    check('Undo brings the suggestion back', (await view()).moves.includes(leakMove));

    // The card's own Discard button.
    await evaluate(panel, `document.getElementById('toast').textContent = ''`);
    const cardAt = Date.now();
    await evaluate(panel, `${leakCard}.querySelector('.btn-primary').click()`);
    let cardToast = '';
    while (Date.now() - cardAt < 20_000 && !cardToast) {
      await sleep(250);
      cardToast = await evaluate(panel, `document.getElementById('toast').textContent`);
    }
    const gammaDiscarded = await evaluate(panel, `chrome.tabs.query({ title: 'Gamma leaky' }).then(([t]) => t.discarded)`);
    check("the card's Discard frees the leaking tab and says so", gammaDiscarded && /left the chat/.test(cardToast), `${cardToast} (${Date.now() - cardAt} ms)`);
    await shot(panel, 'panel-after-discard.png');
  }

  // Settings persist to chrome.storage.local.
  await evaluate(panel, `document.getElementById('open-settings').click()`);
  await sleep(400);
  await shot(panel, 'panel-settings.png');
  await evaluate(panel, `(() => { const i = document.getElementById('pref-idle'); i.value = '45'; i.dispatchEvent(new Event('change')); document.querySelector('#pref-badge [data-value="system"]').click(); })()`);
  await sleep(800);
  const saved = await evaluate(panel, `chrome.storage.local.get('prefs').then(({ prefs }) => prefs)`);
  check('settings save', saved.idleMinutes === 45 && saved.badge === 'system', `idle ${saved.idleMinutes}, badge ${saved.badge}`);
  await sleep(1500);
  const systemBadge = await evaluate(panel, `chrome.action.getBadgeText({})`);
  check('badge follows the setting', /^\d+%$/.test(systemBadge), systemBadge);
  await evaluate(panel, `document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))`);

  // The graph lives in storage.local so it is still there after Chrome restarts.
  const history = await evaluate(panel, `chrome.storage.local.get('history').then(({ history }) => history?.length ?? 0)`);
  check('the service worker records history for the graph', history >= 2, `${history} points`);
  const cpuPoints = await evaluate(panel, `chrome.storage.local.get('history').then(({ history }) => (history ?? []).filter((p) => p.cpu != null).length)`);
  check('history carries system CPU from chrome.system.cpu', cpuPoints >= 1, `${cpuPoints} points`);
  const heavyRows = await evaluate(panel, `document.querySelectorAll('#heavy .heavy-row').length`);
  check('Heavy apps lists no app when no heavy site is open', heavyRows === 0, `${heavyRows} rows`);
} catch (error) {
  check('run completed', false, error.stack);
} finally {
  const unexpected = errors.filter((e) => !/Failed to load resource|favicon/i.test(e));
  check('no uncaught errors in the panel or service worker', unexpected.length === 0, unexpected.join(' | '));
  if (results.some((r) => !r.ok)) exitCode = 1;
  try { await send('Browser.close', {}, undefined, 5000); } catch { /* already gone */ }
  const exited = new Promise((r) => (browser.exitCode != null || browser.signalCode ? r() : browser.once('exit', r)));
  await Promise.race([exited, sleep(5000)]);
  browser.kill('SIGKILL');
  server.close();
  await exited;
  try {
    rmSync(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 300 });
  } catch (error) {
    console.log(`Could not remove ${profile}: ${error.message}`);
  }
  console.log(`\n${results.filter((r) => r.ok).length}/${results.length} passed. Screenshots in ${OUT}`);
  process.exit(exitCode);
}
