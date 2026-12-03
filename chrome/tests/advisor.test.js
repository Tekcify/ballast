import { test } from 'node:test';
import assert from 'node:assert/strict';

import { advise, idleOf } from '../src/core/advisor.js';
import { GrowthTracker } from '../src/core/growth.js';
import { DEFAULT_PREFS, afterDiscard, tabInfo, unitsFromProcesses, unitsFromTabs, withDefaults } from '../src/core/model.js';
import { Pressure } from '../src/core/pressure.js';

const MB = 1_048_576;
const NOW = Date.UTC(2026, 11, 2, 12, 0, 0);
const MIN = 60_000;

let nextTab = 1;
function tab(overrides = {}) {
  const id = overrides.id ?? nextTab++;
  return {
    id, windowId: 1, title: `Tab ${id}`, url: `https://site${id}.example/`, host: `site${id}.example`,
    active: false, focused: false, pinned: false, audible: false, discarded: false, autoDiscardable: true,
    minimized: false, lastTouched: NOW - 5 * MIN, touchTracked: true, ...overrides,
  };
}

let nextProcess = 100;
function proc(mb, tabs = [], overrides = {}) {
  const id = overrides.processId ?? nextProcess++;
  return {
    key: `p:${id}`, source: 'process', type: 'renderer', name: tabs[0]?.host ?? 'background', label: tabs[0]?.title ?? '',
    processId: id, osProcessId: id + 9000, memoryBytes: mb * MB, cpu: 1, tabs, others: [],
    isSelf: false, essential: false, canEnd: true, transient: false, ignoreKey: tabs[0]?.host ?? 'background', ...overrides,
  };
}

function run(units, { pressure = Pressure.Normal, growth = new GrowthTracker(), prefs = {} } = {}) {
  return advise({
    units, pressure, growth, prefs: withDefaults(prefs), now: NOW,
    memory: { capacity: 16 * 1024 * MB, availableCapacity: 1024 * MB }, chromeBytes: 3000 * MB,
  });
}

test('a heavy background tab is the move', () => {
  const { apps } = run([proc(1200, [tab({ host: 'figma.com' })], { name: 'figma.com' })]);
  assert.equal(apps.length, 1);
  assert.equal(apps[0].headline, 'figma.com is hogging RAM');
  assert.equal(apps[0].kind, 'heavy');
  assert.equal(apps[0].action, 'discard');
  assert.match(apps[0].detail, /^1\.2 GB across 1 tab/);
});

test('the tab you are looking at is left alone unless memory is critical', () => {
  const units = [proc(2000, [tab({ active: true, focused: true })])];
  assert.equal(run(units).apps.length, 0);
  const critical = run(units, { pressure: Pressure.Critical }).apps;
  assert.equal(critical.length, 1);
  assert.match(critical[0].detail, /you're on it rn, so save your work first/);
  assert.equal(critical[0].action, 'close', 'Chrome cannot discard an active tab');
});

test('idle time outranks a slightly bigger tab you just used', () => {
  const idle = proc(900, [tab({ lastTouched: NOW - 45 * MIN })], { name: 'idle.example' });
  const busy = proc(1000, [tab({ lastTouched: NOW - 2 * MIN })], { name: 'busy.example' });
  const { apps } = run([busy, idle]);
  assert.deepEqual(apps.map((a) => a.name), ['idle.example', 'busy.example']);
  assert.match(apps[0].detail, /you haven't touched it in 45m/);
});

test("an idle tab under the heavy line is 'sitting idle', not hogging", () => {
  const { apps } = run([proc(300, [tab({ lastTouched: NOW - 30 * MIN })], { name: 'docs.example' })]);
  assert.equal(apps[0].headline, 'docs.example is sitting idle');
  assert.equal(apps[0].kind, 'idle');
});

test('without Ballast tracking, idle comes from lastAccessed and says so', () => {
  const { apps } = run([proc(300, [tab({ lastTouched: NOW - 3 * 60 * MIN, touchTracked: false })])]);
  assert.match(apps[0].detail, /you last opened it 3h ago/);
});

test('small processes and Chrome internals are never suggested', () => {
  const units = [
    proc(150, [tab({ lastTouched: NOW - 120 * MIN })]),
    proc(2000, [], { type: 'gpu', essential: true, name: 'GPU process' }),
    proc(2000, [], { type: 'browser', essential: true, canEnd: false, name: 'Chrome' }),
  ];
  assert.equal(run(units, { pressure: Pressure.Critical }).apps.length, 0);
});

test('never suggest is respected, case-insensitively', () => {
  const units = [proc(1500, [tab({ host: 'mail.google.com' })], { ignoreKey: 'mail.google.com' })];
  assert.equal(run(units, { prefs: { ignored: ['Mail.Google.com'] } }).apps.length, 0);
});

test('steady growth is called out and discarding is the fix', () => {
  const growth = new GrowthTracker();
  const leaking = proc(400, [tab()], { name: 'leaky.example', processId: 7 });
  for (let i = 0; i < 8; i++) growth.record([{ key: 'p:7', memoryBytes: (400 + i * 40) * MB }], NOW - (7 - i) * 30_000);
  const { apps } = run([{ ...leaking, memoryBytes: 680 * MB }], { growth });
  assert.equal(apps[0].headline, 'leaky.example keeps growing, kinda sus');
  assert.equal(apps[0].kind, 'leak');
  assert.match(apps[0].detail, /it grew 80 MB\/min for the last 3m/);
  assert.match(apps[0].detail, /Discard it and you get that memory back\. It reloads when you click it\.$/);
});

test('a background extension ranks below a tab of the same size and is ended, not discarded', () => {
  const ext = proc(1000, [], { type: 'extension', name: 'Big Extension' });
  const tabbed = proc(1000, [tab()], { name: 'tab.example' });
  const { apps } = run([ext, tabbed]);
  assert.deepEqual(apps.map((a) => a.name), ['tab.example', 'Big Extension']);
  assert.equal(apps[1].action, 'end');
  assert.match(apps[1].detail, /in one extension process/);
});

test('audio and pinned tabs say why they rank lower', () => {
  const { apps } = run([proc(1000, [tab({ pinned: true, audible: true })])]);
  assert.match(apps[0].detail, /you pinned it and it's playing audio, so pause it from inside first\.$/);
  assert.ok(apps[0].holdsLiveState);
});

test('a renderer shared with the active tab can only be partly freed', () => {
  const { apps } = run([proc(2000, [tab({ active: true }), tab()], { name: 'shared.example' })]);
  assert.equal(apps[0].action, 'discard');
  assert.equal(apps[0].partial, true);
});

test('memory pressure adds a system card first', () => {
  const advice = run([], { pressure: Pressure.Warning });
  assert.equal(advice.system[0].headline, 'Memory is getting cooked');
  assert.equal(advice.system[0].detail, '1.0 GB left of 16 GB. Chrome is holding 2.9 GB of it.');
});

// Tab mode, for Chrome channels without chrome.processes

test('tab mode ranks idle tabs and skips active and discarded ones', () => {
  const units = unitsFromTabs([
    tab({ id: 1, host: 'old.example', lastTouched: NOW - 300 * MIN }),
    tab({ id: 2, host: 'recent.example', lastTouched: NOW - 25 * MIN }),
    tab({ id: 3, host: 'fresh.example', lastTouched: NOW - 2 * MIN }),
    tab({ id: 4, active: true, lastTouched: NOW - 500 * MIN }),
    tab({ id: 5, discarded: true, lastTouched: NOW - 500 * MIN }),
  ]);
  const { apps } = run(units);
  assert.deepEqual(apps.map((a) => a.name), ['old.example', 'recent.example']);
  assert.equal(apps[0].headline, 'old.example is sitting idle');
  assert.equal(apps[0].detail, "You haven't touched it in 5h. Discard it and it reloads when you click it.");
  assert.equal(apps[0].reclaimBytes, 0, 'no size is claimed when Chrome does not report one');
});

test('a tab in a minimized window counts as idle even if it is the active one there', () => {
  const t = tab({ active: true, minimized: true, lastTouched: NOW - 40 * MIN });
  assert.equal(idleOf({ tabs: [t] }, NOW).ms, 40 * MIN);
});

// Model

test('processes map their tasks onto tabs, and Ballast recognises itself', () => {
  const tabs = new Map([[11, tabInfo({ id: 11, windowId: 1, url: 'https://www.github.com/x', title: 'PR', active: true }, { focusedWindowId: 1 })]]);
  const units = unitsFromProcesses({
    1: { id: 1, osProcessId: 501, type: 'browser', privateMemory: 300 * MB, tasks: [{ title: 'Browser' }] },
    2: { id: 2, osProcessId: 502, type: 'renderer', privateMemory: 200 * MB, cpu: 3, tasks: [{ title: 'Tab: PR', tabId: 11 }, { title: 'Subframe: https://ads.example/' }] },
    3: { id: 3, osProcessId: 503, type: 'extension', privateMemory: 40 * MB, tasks: [{ title: 'Extension: Ballast for Chrome' }] },
    4: { id: 4, osProcessId: 504, type: 'utility', privateMemory: 20 * MB, tasks: [{ title: 'Utility: Network Service' }] },
  }, tabs, { selfId: 'iakohfblekdgcdbimlbpjfmgehknimij', selfNames: ['Ballast for Chrome', 'Ballast'] });

  const byId = Object.fromEntries(units.map((u) => [u.processId, u]));
  assert.equal(byId[2].key, 'p:2:502', 'keyed by Chrome id and OS pid, since Chrome reuses its id on relaunch');
  assert.equal(byId[1].canEnd, false);
  assert.equal(byId[2].name, 'github.com');
  assert.equal(byId[2].tabs[0].focused, true);
  assert.deepEqual(byId[2].others, ['https://ads.example/']);
  assert.equal(byId[3].isSelf, true);
  assert.equal(byId[3].canEnd, false);
  assert.equal(byId[4].name, 'Network Service');
  assert.equal(byId[4].essential, true);
  assert.equal(byId[4].canEnd, true);
});

test('defaults are the documented ones', () => {
  assert.deepEqual({ ...DEFAULT_PREFS }, {
    idleMinutes: 20, heavyMB: 800, growthMBPerMinute: 30, headsUp: true, badge: 'chrome', ignored: [],
  });
});

test("Chrome's own toolbar renderer and extension workers are named and protected", () => {
  const units = unitsFromProcesses({
    5: { id: 5, osProcessId: 505, type: 'renderer', tasks: [{ title: 'Tool: Toolbar' }, { title: 'Tool: Omnibox' }] },
    6: { id: 6, osProcessId: 506, type: 'service_worker', tasks: [{ title: 'Service Worker: chrome-extension://glbjnfimcajjenihimblfaponejbkoph/background.js' }] },
    7: { id: 7, osProcessId: 507, type: 'extension', tasks: [{ title: 'Service Worker: chrome-extension://iakohfblekdgcdbimlbpjfmgehknimij/src/background.js' }, { title: 'Extension: Ballast', tabId: 99 }] },
  }, new Map(), { selfId: 'iakohfblekdgcdbimlbpjfmgehknimij', selfNames: ['Ballast for Chrome', 'Ballast'] });
  const [toolbar, worker, self] = units;
  assert.equal(toolbar.name, "Chrome's toolbar");
  assert.equal(toolbar.canEnd, false);
  assert.equal(toolbar.essential, true);
  assert.equal(worker.name, 'Extension worker');
  assert.match(worker.label, /glbjnfim/);
  assert.equal(self.isSelf, true, 'found by extension id even when the task uses the short name');
  assert.equal(self.canEnd, false);
});

// What a renderer is doing after its tabs were discarded

const renderer = (others = []) => ({ type: 'renderer', osProcessId: 900, others, tabs: [] });
const discardedTab = new Map([[1, { id: 1, discarded: true }], [2, { id: 2, discarded: false }]]);

test('a renderer that exited, or was replaced by a new OS process, is gone', () => {
  assert.equal(afterDiscard(renderer(), null, discardedTab), 'gone');
  assert.equal(afterDiscard(renderer(), { osProcessId: 901, tasks: [] }, discardedTab), 'gone');
});

test('a renderer kept alive only for discarded tabs is lingering and safe to end', () => {
  assert.equal(afterDiscard(renderer(), { osProcessId: 900, tasks: [{ title: 'Tab: x', tabId: 1 }] }, discardedTab), 'lingering');
  assert.equal(afterDiscard(renderer(), { osProcessId: 900, tasks: [{ title: 'Renderer' }] }, discardedTab), 'lingering');
});

test('a renderer still showing a tab, or serving frames for others, is left alone', () => {
  assert.equal(afterDiscard(renderer(), { osProcessId: 900, tasks: [{ title: 'Tab: y', tabId: 2 }] }, discardedTab), 'in-use');
  assert.equal(afterDiscard(renderer(), { osProcessId: 900, tasks: [{ title: 'Tab: gone', tabId: 3 }] }, discardedTab), 'in-use');
  assert.equal(afterDiscard(renderer(['https://ads.example/']), { osProcessId: 900, tasks: [] }, discardedTab), 'shared');
  assert.equal(afterDiscard({ ...renderer(), type: 'extension' }, { osProcessId: 900, tasks: [] }, discardedTab), 'shared');
  assert.equal(afterDiscard(renderer(), { osProcessId: 900, tasks: [{ title: 'a' }, { title: 'b' }] }, discardedTab), 'in-use');
});
