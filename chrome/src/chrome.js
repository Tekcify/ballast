// Everything that touches chrome.* lives here, shared by the panel and the
// service worker. The core/ modules stay pure so they can be tested in Node.

import { afterDiscard, tabInfo, unitsFromProcesses, unitsFromTabs, chromeTotal, discardableTabs, withDefaults } from './core/model.js';
import { pressureOf } from './core/pressure.js';
import { totalsOf } from './core/cpu.js';
import { add as addWin } from './core/wins.js';

export const hasProcessesApi = () => typeof chrome !== 'undefined' && !!chrome.processes?.onUpdatedWithMemory;

const manifest = chrome.runtime.getManifest();
const SELF = { selfId: chrome.runtime.id, selfNames: [manifest.name, manifest.short_name].filter(Boolean) };

/** How long the gentle action gets before Ballast looks again, as in the
 *  desktop Quitter. */
export const GRACE_MS = 3000;

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/**
 * One snapshot of every process. Listens for the next onUpdatedWithMemory
 * event because only the event carries CPU; falls back to getProcessInfo,
 * which still reports private memory.
 */
export function sampleProcesses(timeoutMs = 3000) {
  if (!hasProcessesApi()) return Promise.resolve(null);
  return new Promise((resolve) => {
    let done = false;
    const finish = (value) => {
      if (done) return;
      done = true;
      clearTimeout(timer);
      chrome.processes.onUpdatedWithMemory.removeListener(onUpdate);
      resolve(value);
    };
    const onUpdate = (processes) => finish(processes);
    chrome.processes.onUpdatedWithMemory.addListener(onUpdate);
    const timer = setTimeout(async () => {
      try {
        finish(await chrome.processes.getProcessInfo([], true));
      } catch {
        finish(null);
      }
    }, timeoutMs);
  });
}

export async function readTabs(lastActive = {}) {
  const [tabs, windows] = await Promise.all([
    chrome.tabs.query({}),
    chrome.windows.getAll({ windowTypes: ['normal', 'popup', 'app'] }),
  ]);
  const focused = windows.find((w) => w.focused);
  const minimizedWindowIds = new Set(windows.filter((w) => w.state === 'minimized').map((w) => w.id));
  const ctx = { focusedWindowId: focused?.id, minimizedWindowIds, lastActive };
  return tabs.map((tab) => tabInfo(tab, ctx));
}

export async function readMemory() {
  try {
    return await chrome.system.memory.getInfo();
  } catch {
    return null;
  }
}

/** Running CPU totals per processor; works on every channel. Null when Chrome won't say. */
export async function readCpu() {
  try {
    return totalsOf(await chrome.system.cpu.getInfo());
  } catch {
    return null;
  }
}

/** The shared heavy-apps sheet, copied in by scripts/sync-shared.sh. */
export async function loadHeavySheet() {
  const response = await fetch(chrome.runtime.getURL('src/core/heavy-apps.json'));
  if (!response.ok) throw new Error(`heavy apps sheet failed to load: ${response.status}`);
  return response.json();
}

/** Adds to "Freed so far". The panel and the service worker both call this. */
export async function recordWin(result) {
  const { wins } = await chrome.storage.local.get('wins');
  await chrome.storage.local.set({ wins: addWin(wins, result, Date.now()) });
}

/** What a batch of freeUp outcomes adds to "Freed so far". */
export function winOf(outcomes) {
  return {
    memoryBytes: outcomes.reduce((sum, o) => sum + (o.freedBytes ?? 0), 0),
    tabs: outcomes.reduce((sum, o) => sum + o.discarded, 0),
    ends: outcomes.filter((o) => o.ended).length,
  };
}

/** Chrome's own HTTP cache, for every site and all time. Needs the optional
 *  browsingData permission. Sign-ins, history and passwords stay. */
export async function clearCache() {
  await chrome.browsingData.removeCache({});
}

export async function readPrefs() {
  const { prefs } = await chrome.storage.local.get('prefs');
  return withDefaults(prefs);
}

export async function savePrefs(prefs) {
  await chrome.storage.local.set({ prefs: withDefaults(prefs) });
}

/** Builds the full picture from already-fetched pieces. */
export function buildSnapshot({ processes, tabs, memory }) {
  const tabsById = new Map(tabs.map((t) => [t.id, t]));
  const units = processes ? unitsFromProcesses(processes, tabsById, SELF) : unitsFromTabs(tabs);
  return {
    mode: processes ? 'processes' : 'tabs',
    units,
    tabs,
    memory,
    pressure: pressureOf(memory),
    chromeBytes: processes ? chromeTotal(units) : null,
    discardedCount: tabs.filter((t) => t.discarded).length,
  };
}

// MARK: Actions

/** Discards each tab that can be discarded. Chrome refuses the active tab
 *  and returns undefined for a tab it would not unload. */
export async function discardTabs(tabIds) {
  const discarded = [];
  const skipped = [];
  for (const id of tabIds) {
    try {
      const tab = await chrome.tabs.get(id);
      if (tab.active) { skipped.push({ id, reason: 'active' }); continue; }
      if (tab.discarded) { discarded.push(id); continue; }
      // With Chrome's older discard the tab comes back under a new id.
      const result = await chrome.tabs.discard(id);
      if (result) discarded.push(result.id);
      else skipped.push({ id, reason: 'refused' });
    } catch {
      skipped.push({ id, reason: 'gone' });
    }
  }
  return { discarded, skipped };
}

export async function closeTabs(tabIds) {
  const live = [];
  for (const id of tabIds) {
    try { await chrome.tabs.get(id); live.push(id); } catch { /* already closed */ }
  }
  if (live.length) await chrome.tabs.remove(live);
  return live.length;
}

export async function focusTab(tab) {
  await chrome.tabs.update(tab.id, { active: true });
  await chrome.windows.update(tab.windowId, { focused: true });
}

async function currentProcess(processId) {
  try {
    return (await chrome.processes.getProcessInfo(processId, false))[processId] ?? null;
  } catch {
    return null;
  }
}

/**
 * Ends a process only if it is still the one the panel showed: same Chrome id,
 * same OS process id, same type. Chrome reuses its process id when a renderer
 * is relaunched, so the OS pid is what proves it is the same process, the
 * same guard Ballast applies before ending anything on Windows.
 *
 * terminate() is not trusted on its own: on Linux it resolves false even after
 * the renderer is gone. Ballast looks again and reports what it sees.
 */
export async function endProcess(unit) {
  if (!hasProcessesApi() || !unit.canEnd) return { ok: false, reason: 'not allowed' };
  const current = await currentProcess(unit.processId);
  if (!current) return { ok: false, reason: 'gone' };
  if (current.osProcessId !== unit.osProcessId || current.type !== unit.type) {
    return { ok: false, reason: 'changed' };
  }
  try {
    await chrome.processes.terminate(unit.processId);
  } catch (error) {
    return { ok: false, reason: String(error?.message ?? error) };
  }
  for (let i = 0; i < 10; i++) {
    const now = await currentProcess(unit.processId);
    if (!now || now.osProcessId !== unit.osProcessId) return { ok: true, reason: null };
    await sleep(200);
  }
  return { ok: false, reason: 'still running' };
}

/**
 * Ballast's quit, translated for Chrome. Ask nicely first by discarding every
 * tab that can go, wait the grace period, then look again:
 *  - a renderer that exited on its own is done;
 *  - one Chrome kept alive while serving only discarded tabs is ended, since
 *    nothing you can see is in it and the tabs reload when clicked;
 *  - one still holding a tab you're on, or frames for other tabs, is left.
 */
export async function freeUp(units, { grace = GRACE_MS } = {}) {
  const outcomes = [];
  for (const unit of units) {
    const ids = discardableTabs(unit).map((t) => t.id);
    const result = await discardTabs(ids);
    outcomes.push({
      unit,
      name: unit.name,
      discarded: result.discarded.length,
      leftForYou: unit.tabs.filter((t) => t.active).length + result.skipped.filter((s) => s.reason !== 'gone').length,
      state: unit.source === 'process' ? null : 'gone',
      ended: false,
    });
  }

  await sleep(grace);
  const tabsNow = new Map((await chrome.tabs.query({})).map((t) => [t.id, t]));
  for (const outcome of outcomes) {
    if (outcome.state) continue;
    outcome.state = afterDiscard(outcome.unit, await currentProcess(outcome.unit.processId), tabsNow);
    if (outcome.state === 'lingering' && outcome.unit.canEnd) {
      const ended = await endProcess(outcome.unit);
      outcome.ended = ended.ok;
      if (ended.ok) outcome.state = 'gone';
    }
  }
  // A process that left hands back what it held; a discard that left it running
  // hands back nothing Ballast can count.
  return outcomes.map(({ unit, ...rest }) => ({
    ...rest,
    stillRunning: rest.state !== 'gone',
    freedBytes: rest.state === 'gone' && unit.source === 'process' ? unit.memoryBytes ?? 0 : 0,
  }));
}

/** Totals Chrome (or the system, without the processes API) before and after,
 *  so "Make room" reports what actually came back rather than an estimate. */
export async function measure() {
  const processes = await sampleProcesses();
  if (processes) {
    let total = 0;
    for (const p of Object.values(processes)) total += p.privateMemory ?? 0;
    return { kind: 'chrome', bytes: total };
  }
  const memory = await readMemory();
  return memory ? { kind: 'system-available', bytes: memory.availableCapacity } : null;
}

export function reclaimed(before, after) {
  if (!before || !after || before.kind !== after.kind) return null;
  return before.kind === 'chrome' ? before.bytes - after.bytes : after.bytes - before.bytes;
}

export function faviconUrl(pageUrl, size = 32) {
  if (!pageUrl) return null;
  const url = new URL(chrome.runtime.getURL('/_favicon/'));
  url.searchParams.set('pageUrl', pageUrl);
  url.searchParams.set('size', String(size));
  return url.toString();
}
