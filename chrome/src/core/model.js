// Turns raw chrome.processes / chrome.tabs data into "units", the rows the
// panel lists and the Advisor scores. A unit is one Chrome process when the
// processes API is available, or one tab when it is not. Pure functions of
// plain data, so the tests can feed them captured payloads.

export const DEFAULT_PREFS = Object.freeze({
  idleMinutes: 20,
  heavyMB: 800,
  growthMBPerMinute: 30,
  headsUp: true,
  badge: 'chrome',
  ignored: [],
});

export function withDefaults(prefs) {
  return { ...DEFAULT_PREFS, ...(prefs ?? {}), ignored: [...(prefs?.ignored ?? [])] };
}

export function hostOf(url) {
  if (!url) return '';
  try {
    const u = new URL(url);
    if (u.protocol === 'http:' || u.protocol === 'https:') return u.hostname.replace(/^www\./, '');
    if (u.protocol === 'chrome-extension:') return 'extension page';
    if (u.protocol === 'file:') return 'local file';
    return u.hostname ? `${u.protocol}//${u.hostname}` : `${u.protocol}${u.pathname}`;
  } catch {
    return '';
  }
}

/**
 * @param {chrome.tabs.Tab} tab
 * @param {{focusedWindowId?: number, minimizedWindowIds?: Set<number>, lastActive?: Record<string, number>}} ctx
 */
export function tabInfo(tab, ctx = {}) {
  const url = tab.url || tab.pendingUrl || '';
  const host = hostOf(url);
  const tracked = ctx.lastActive?.[tab.id];
  return {
    id: tab.id,
    windowId: tab.windowId,
    title: tab.title || host || 'Untitled',
    url,
    host,
    active: !!tab.active,
    focused: !!tab.active && tab.windowId === ctx.focusedWindowId,
    pinned: !!tab.pinned,
    audible: !!tab.audible,
    discarded: !!tab.discarded,
    autoDiscardable: tab.autoDiscardable !== false,
    minimized: ctx.minimizedWindowIds?.has(tab.windowId) ?? false,
    lastTouched: tracked ?? tab.lastAccessed ?? null,
    touchTracked: tracked != null,
  };
}

const PREFIXES = ['Extension: ', 'Utility: ', 'Service Worker: ', 'Subframe: ', 'Tab: ', 'App: ', 'Background Page: ', 'Worker: ', 'Plugin: ', 'Tool: '];

function stripPrefix(title) {
  for (const prefix of PREFIXES) if (title.startsWith(prefix)) return title.slice(prefix.length);
  return title;
}

const TYPE_NAMES = {
  browser: 'Chrome',
  gpu: 'GPU process',
  utility: 'Utility',
  renderer: 'Renderer',
  extension: 'Extension',
  service_worker: 'Service worker',
  worker: 'Worker',
  plugin: 'Plugin',
  nacl: 'Native Client',
  notification: 'Notification',
  other: 'Other',
};

export function typeName(type) {
  return TYPE_NAMES[type] ?? type;
}

/** Processes that keep Chrome itself running. Never suggested; the browser
 *  process cannot be ended at all, the rest only after a confirm. */
const ESSENTIAL = new Set(['browser', 'gpu', 'utility', 'other', 'nacl', 'notification']);
/** Processes that come and go on their own, like Ballast's Transient set. */
const TRANSIENT = new Set(['service_worker', 'worker']);

export function categoryOf(unit) {
  if (unit.tabs.length > 0 || unit.type === 'tab') return 'tabs';
  if (unit.type === 'extension') return 'extensions';
  return 'other';
}

/** Chrome draws parts of its own window, such as the toolbar and omnibox,
 *  in a renderer whose tasks are titled "Tool: …". Ending it would break the
 *  browser window, so it is treated like the browser process. */
function isChromeUi(type, titles) {
  return type === 'renderer' && titles.length > 0 && titles.every((t) => t.startsWith('Tool: '));
}

function extensionIdOf(title) {
  return /chrome-extension:\/\/([a-p]{32})\//.exec(title)?.[1] ?? null;
}

/**
 * @param {Record<string, chrome.processes.Process>} processes keyed by Chrome's process id
 * @param {Map<number, ReturnType<typeof tabInfo>>} tabsById
 * @param {{selfId?: string, selfNames?: string[]}} ctx
 */
export function unitsFromProcesses(processes, tabsById, ctx = {}) {
  const units = [];
  for (const process of Object.values(processes ?? {})) {
    const seen = new Set();
    const tabs = [];
    const others = [];
    for (const task of process.tasks ?? []) {
      if (task.tabId != null && tabsById.has(task.tabId)) {
        if (!seen.has(task.tabId)) tabs.push(tabsById.get(task.tabId));
        seen.add(task.tabId);
      } else if (task.title) {
        others.push(task.title);
      }
    }

    const type = process.type;
    const titles = (process.tasks ?? []).map((t) => t.title ?? '');
    const isSelf = titles.some((t) => (ctx.selfId && extensionIdOf(t) === ctx.selfId)
      || (type === 'extension' && (ctx.selfNames ?? []).includes(stripPrefix(t))));
    const chromeUi = isChromeUi(type, titles);
    const { name, label } = chromeUi
      ? { name: "Chrome's toolbar", label: others.map(stripPrefix).join(', ') }
      : describe(type, tabs, others);

    units.push({
      // Chrome reuses its process id when a renderer is relaunched; the OS pid
      // changes, so the pair names one actual process.
      key: `p:${process.id}:${process.osProcessId}`,
      source: 'process',
      type,
      name,
      label,
      processId: process.id,
      osProcessId: process.osProcessId,
      memoryBytes: process.privateMemory ?? null,
      cpu: process.cpu ?? null,
      tabs,
      others: others.map(stripPrefix),
      isSelf,
      essential: ESSENTIAL.has(type) || isSelf || chromeUi,
      canEnd: type !== 'browser' && !isSelf && !chromeUi,
      transient: TRANSIENT.has(type),
      ignoreKey: tabs[0]?.host || name,
    });
  }
  return units;
}

function describe(type, tabs, others) {
  if (tabs.length > 0) {
    const hosts = [...new Set(tabs.map((t) => t.host).filter(Boolean))];
    const name = hosts.length === 1 ? hosts[0] : hosts.length > 1 ? `${hosts[0]} +${hosts.length - 1}` : tabs[0].title;
    return { name, label: tabs[0].title };
  }
  if (type === 'browser') return { name: 'Chrome', label: 'Browser process' };
  if (type === 'gpu') return { name: 'GPU process', label: 'Draws pages and video' };
  const first = others[0] ? stripPrefix(others[0]) : typeName(type);
  if (type === 'renderer') {
    if (others.length === 0 || /^spare renderer$/i.test(first)) return { name: 'Spare renderer', label: 'Kept ready for your next tab' };
    if (others[0].startsWith('Subframe: ')) return { name: hostOf(first) || first, label: 'Embedded in other tabs' };
    return { name: hostOf(first) || first, label: typeName(type) };
  }
  if (type === 'service_worker' || type === 'worker') {
    const extId = extensionIdOf(others[0] ?? '');
    if (extId) return { name: 'Extension worker', label: `Background script of extension ${extId.slice(0, 8)}…` };
    const host = hostOf(first);
    return { name: host || first, label: typeName(type) };
  }
  return { name: first, label: typeName(type) };
}

/** One unit per tab, for Chrome channels without the processes API. */
export function unitsFromTabs(tabInfos) {
  return tabInfos.map((tab) => ({
    key: `t:${tab.id}`,
    source: 'tab',
    type: 'tab',
    name: tab.host || tab.title,
    label: tab.title,
    processId: null,
    osProcessId: null,
    memoryBytes: null,
    cpu: null,
    tabs: [tab],
    others: [],
    isSelf: false,
    essential: false,
    canEnd: false,
    transient: false,
    ignoreKey: tab.host || tab.title,
  }));
}

export function chromeTotal(units) {
  let total = 0;
  let known = false;
  for (const unit of units) {
    if (unit.memoryBytes != null) {
      total += unit.memoryBytes;
      known = true;
    }
  }
  return known ? total : null;
}

/** Tabs the gentle action can unload: Chrome refuses to discard an active tab. */
export function discardableTabs(unit) {
  return unit.tabs.filter((t) => !t.active && !t.discarded);
}

/**
 * After a discard, Chrome can keep the renderer running with all of its
 * memory: in place, with the discarded tab still listed as its task, or as a
 * bare orphan. Decides what that process is now doing, so Ballast only ends
 * one that serves nothing you can see.
 *
 * @param unit the process as it was before the discard
 * @param after the same process now, from chrome.processes, or null if gone
 * @param tabsNow the current tabs by id
 * @returns 'gone' | 'lingering' (safe to end) | 'shared' | 'in-use'
 */
export function afterDiscard(unit, after, tabsNow) {
  if (!after || after.osProcessId !== unit.osProcessId) return 'gone';
  if (unit.type !== 'renderer' || unit.others.length > 0) return 'shared';
  let bare = 0;
  for (const task of after.tasks ?? []) {
    if (task.tabId == null) bare++;
    else if (!tabsNow.get(task.tabId)?.discarded) return 'in-use';
  }
  return bare <= 1 ? 'lingering' : 'in-use';
}
