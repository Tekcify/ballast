// Ballast's monitor loop for Chrome. Every 30 seconds (the shortest period
// chrome.alarms allows) it samples memory, feeds the growth tracker, records
// the graph, updates the toolbar badge and decides on a heads-up. The panel
// samples live on its own while it is open and reads this state for history.

import { advise } from './core/advisor.js';
import { bytes, badgeBytes, percent } from './core/fmt.js';
import { GrowthTracker } from './core/growth.js';
import { Decision, HeadsUpPolicy } from './core/headsup.js';
import { discardableTabs } from './core/model.js';
import { Pressure, pressureLabel } from './core/pressure.js';
import { buildSnapshot, freeUp, readMemory, readPrefs, readTabs, sampleProcesses } from './chrome.js';

const ALARM = 'sample';
const NOTE_ID = 'ballast-heads-up';
const HISTORY_MS = 30 * 60_000;
// The panel and every action ask for an extra sample. Growth only counts
// samples at least this far apart, so a burst of extra ticks cannot squeeze
// the 16-sample window under the minute the leak check needs.
const GROWTH_SPACING_MS = 25_000;
const SNOOZE_MS = 60 * 60_000;

const BADGE_COLORS = {
  [Pressure.Normal]: '#5B6CD6',
  [Pressure.Warning]: '#C67A2E',
  [Pressure.Critical]: '#BD4940',
};

// Service worker events can interleave across awaits; every read-modify-write
// of session state goes through this queue so updates are not lost.
let queue = Promise.resolve();
function serial(fn) {
  const run = queue.then(fn, fn);
  queue = run.catch(() => {});
  return run;
}

async function session(keys) {
  return chrome.storage.session.get(keys);
}

function ensureAlarm() {
  chrome.alarms.get(ALARM).then((alarm) => {
    if (!alarm) chrome.alarms.create(ALARM, { periodInMinutes: 0.5, delayInMinutes: 0.5 });
  });
}

function tick() {
  return serial(async () => {
    const now = Date.now();
    const s = await session(['growth', 'growthAt', 'headsUp', 'lastActive', 'history']);
    const prefs = await readPrefs();
    const lastActive = s.lastActive ?? {};

    const [memory, processes, tabs] = await Promise.all([readMemory(), sampleProcesses(), readTabs(lastActive)]);

    const openIds = new Set(tabs.map((t) => String(t.id)));
    for (const id of Object.keys(lastActive)) if (!openIds.has(id)) delete lastActive[id];
    for (const tab of tabs) if (tab.active && !tab.minimized) lastActive[tab.id] = now;

    const snapshot = buildSnapshot({ processes, tabs, memory });
    const growth = GrowthTracker.fromJSON(s.growth);
    let growthAt = s.growthAt ?? 0;
    if (now - growthAt >= GROWTH_SPACING_MS) {
      growth.record(snapshot.units, now);
      growthAt = now;
    }

    const history = (s.history ?? []).concat([{
      t: now,
      total: memory?.capacity ?? 0,
      available: memory?.availableCapacity ?? 0,
      chrome: snapshot.chromeBytes,
      pressure: snapshot.pressure,
    }]).filter((p) => p.t >= now - HISTORY_MS);

    const advice = advise({ ...snapshot, growth, prefs, now });
    await setBadge(snapshot, prefs);

    const policy = new HeadsUpPolicy(s.headsUp);
    if (prefs.headsUp) {
      const visible = NOTE_ID in (await chrome.notifications.getAll());
      const decision = policy.observe(snapshot.pressure, visible, now);
      if (decision === Decision.Present) await presentHeadsUp(snapshot, advice);
      if (decision === Decision.Recover) await chrome.notifications.clear(NOTE_ID);
    }

    await chrome.storage.session.set({
      growth: growth.toJSON(),
      growthAt,
      headsUp: policy.toJSON(),
      lastActive,
      history,
      mode: snapshot.mode,
      // The panel paints this at once, then replaces it with live data.
      processes: processes ?? null,
      processesAt: now,
    });
  }).catch((error) => console.error('Ballast sample failed', error));
}

async function setBadge(snapshot, prefs) {
  const { memory, chromeBytes, pressure } = snapshot;
  let text = '';
  if (prefs.badge === 'chrome' && chromeBytes != null) text = badgeBytes(chromeBytes);
  else if (prefs.badge !== 'off' && memory?.capacity) text = percent(1 - memory.availableCapacity / memory.capacity);

  const parts = [`Ballast · ${pressureLabel(pressure)}`];
  if (chromeBytes != null) parts.push(`Chrome is using ${bytes(chromeBytes)}`);
  if (memory?.capacity) parts.push(`${bytes(memory.capacity - memory.availableCapacity)} of ${bytes(memory.capacity)} used`);

  await Promise.all([
    chrome.action.setBadgeText({ text }),
    chrome.action.setBadgeBackgroundColor({ color: BADGE_COLORS[pressure] ?? BADGE_COLORS[Pressure.Normal] }),
    chrome.action.setBadgeTextColor?.({ color: '#FFFFFF' }),
    chrome.action.setTitle({ title: parts.join('\n') }),
  ]);
}

async function presentHeadsUp(snapshot, advice) {
  const system = advice.system[0];
  const top = advice.apps[0];
  const unit = top && snapshot.units.find((u) => u.key === top.unitKey);
  const canDiscard = top?.action === 'discard' && unit && discardableTabs(unit).length > 0;

  const buttons = [];
  if (canDiscard) buttons.push({ title: `Discard ${top.name}` });
  buttons.push({ title: 'Snooze for an hour' });

  await chrome.notifications.create(NOTE_ID, {
    type: 'basic',
    iconUrl: chrome.runtime.getURL('icons/icon128.png'),
    title: system?.headline ?? 'Memory is getting cooked',
    message: top ? `${top.headline}. ${top.detail}` : system?.detail ?? '',
    buttons,
    priority: snapshot.pressure === Pressure.Critical ? 2 : 1,
  });
  await chrome.storage.session.set({
    notified: { buttons: canDiscard ? ['discard', 'snooze'] : ['snooze'], unit: canDiscard ? unit : null },
  });
}

function openPanelPage() {
  return chrome.tabs.create({ url: chrome.runtime.getURL('src/popup/popup.html?page=1') });
}

// MARK: Listeners, registered synchronously so a cold start still gets them

chrome.runtime.onInstalled.addListener(() => { ensureAlarm(); tick(); });
chrome.runtime.onStartup.addListener(() => { ensureAlarm(); tick(); });
chrome.alarms.onAlarm.addListener((alarm) => { if (alarm.name === ALARM) tick(); });

chrome.tabs.onActivated.addListener(({ tabId, windowId }) => serial(async () => {
  const now = Date.now();
  const { lastActive = {}, activeByWindow = {} } = await session(['lastActive', 'activeByWindow']);
  const previous = activeByWindow[windowId];
  if (previous != null) lastActive[previous] = now;
  lastActive[tabId] = now;
  activeByWindow[windowId] = tabId;
  await chrome.storage.session.set({ lastActive, activeByWindow });
}));

chrome.tabs.onRemoved.addListener((tabId) => serial(async () => {
  const { lastActive = {} } = await session('lastActive');
  delete lastActive[tabId];
  await chrome.storage.session.set({ lastActive });
}));

chrome.notifications.onButtonClicked.addListener((id, index) => {
  if (id !== NOTE_ID) return;
  serial(async () => {
    const { notified, headsUp } = await session(['notified', 'headsUp']);
    const action = notified?.buttons?.[index];
    // The same discard-then-look-again as the panel; the stored unit's OS pid
    // stops it ending a process that has since been reused.
    if (action === 'discard' && notified.unit) await freeUp([notified.unit]);
    if (action === 'snooze') {
      const policy = new HeadsUpPolicy(headsUp);
      policy.snooze(SNOOZE_MS, Date.now());
      await chrome.storage.session.set({ headsUp: policy.toJSON() });
    }
    await chrome.notifications.clear(NOTE_ID);
  });
});

chrome.notifications.onClicked.addListener((id) => {
  if (id !== NOTE_ID) return;
  openPanelPage();
  chrome.notifications.clear(NOTE_ID);
});

chrome.notifications.onClosed.addListener((id, byUser) => {
  if (id !== NOTE_ID || !byUser) return;
  serial(async () => {
    const { headsUp, history = [] } = await session(['headsUp', 'history']);
    const policy = new HeadsUpPolicy(headsUp);
    policy.dismissed(history.at(-1)?.pressure ?? Pressure.Warning, Date.now());
    await chrome.storage.session.set({ headsUp: policy.toJSON() });
  });
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'local' && changes.prefs) tick();
});

chrome.runtime.onMessage.addListener((message, _sender, reply) => {
  if (message?.type === 'tick') {
    tick().then(() => reply({ ok: true }));
    return true;
  }
  return false;
});

ensureAlarm();
