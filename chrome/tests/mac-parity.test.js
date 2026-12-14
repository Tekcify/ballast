// The pieces ported from the Mac app: the pressure log, spike snapshots, system
// CPU, "Freed so far" and Heavy apps for websites.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

import { cpuBetween, totalsOf } from '../src/core/cpu.js';
import { PressureJournal, dayLine } from '../src/core/journal.js';
import { FLOOR_BYTES, appForTab, glance, heavyEnough, heavySites, placeOf, shownOnWeb, sleepable, webApps, webTips } from '../src/core/heavy.js';
import { Pressure } from '../src/core/pressure.js';
import * as spikes from '../src/core/spikes.js';
import { add, isEmpty, withDefaults } from '../src/core/wins.js';

const MB = 1_048_576;
const read = (path) => readFileSync(new URL(path, import.meta.url), 'utf8');
const sheet = JSON.parse(read('../src/core/heavy-apps.json'));
const T0 = 2_000_000_000_000;
const at = (seconds) => T0 + seconds * 1000;
const figma = { name: 'figma.com', bytes: 900 * MB };
const docs = { name: 'docs.google.com', bytes: 400 * MB };
const minutes = (ms) => `${Math.round(ms / 60_000)}m`;

// MARK: Pressure log (cases from the Mac's TimelineTests)

test('the log opens and closes an episode', () => {
  const journal = new PressureJournal();
  assert.equal(journal.observe(Pressure.Normal, 0.5, [figma], at(0)), false);
  assert.equal(journal.observe(Pressure.Warning, 0.9, [figma], at(10)), true);
  assert.ok(journal.open);
  assert.equal(journal.observe(Pressure.Normal, 0.6, [], at(70)), true);
  assert.equal(journal.open, null);
  assert.equal(journal.episodes.length, 1);
  assert.equal(journal.episodes[0].end - journal.episodes[0].start, 60_000);
});

test('the log keeps the culprits from the worst moment', () => {
  const journal = new PressureJournal();
  journal.observe(Pressure.Warning, 0.85, [docs], at(0));
  journal.observe(Pressure.Warning, 0.95, [figma], at(5));
  journal.observe(Pressure.Warning, 0.9, [docs], at(10));
  journal.observe(Pressure.Critical, 0.8, [figma, docs], at(15));
  assert.equal(journal.episodes.length, 1);
  assert.equal(journal.episodes[0].peak, Pressure.Critical);
  assert.deepEqual(journal.episodes[0].culprits, [figma, docs]);
});

test('a flap within the merge gap joins the episode before it', () => {
  const journal = new PressureJournal([], { mergeGap: 120_000 });
  journal.observe(Pressure.Warning, 0.9, [figma], at(0));
  journal.observe(Pressure.Normal, 0.7, [], at(30));
  journal.observe(Pressure.Warning, 0.9, [figma], at(90));
  assert.equal(journal.episodes.length, 1);
  journal.observe(Pressure.Normal, 0.7, [], at(100));
  journal.observe(Pressure.Warning, 0.9, [figma], at(400));
  assert.equal(journal.episodes.length, 2);
});

test('an episode left open when Chrome closed ends where it was last seen', () => {
  const journal = new PressureJournal();
  journal.observe(Pressure.Warning, 0.9, [figma], at(0));
  journal.observe(Pressure.Warning, 0.9, [figma], at(45));
  assert.equal(journal.closeDangling(), true);
  assert.equal(journal.episodes[0].end, at(45));
  assert.equal(journal.closeDangling(), false);
});

test('the log survives a round trip through storage', () => {
  const journal = new PressureJournal();
  journal.observe(Pressure.Critical, 0.97, [figma], at(0));
  const back = PressureJournal.fromJSON(JSON.parse(JSON.stringify(journal.toJSON())));
  assert.deepEqual(back.episodes, journal.episodes);
  assert.deepEqual(PressureJournal.fromJSON(undefined).episodes, []);
});

test('the day names its usual suspect, and nobody when all are tied at one', () => {
  const journal = new PressureJournal([], { mergeGap: 0 });
  for (const [offset, culprit] of [[0, figma], [1000, docs], [2000, figma]]) {
    journal.observe(Pressure.Warning, 0.9, [culprit], at(offset));
    journal.observe(Pressure.Normal, 0.5, [], at(offset + 60));
  }
  const day = journal.summary(at(-1), at(3000));
  assert.equal(day.count, 3);
  assert.equal(day.totalMs, 180_000);
  assert.equal(day.usualSuspect, 'figma.com');
  assert.equal(day.suspectCount, 2);
  assert.equal(journal.summary(at(2500), at(3000)), null);
  assert.equal(dayLine(day, minutes), 'Got cooked 3 times, 3m in total. Usual suspect: figma.com, top of the list 2 times.');

  const tied = new PressureJournal([], { mergeGap: 0 });
  for (const [offset, culprit] of [[0, figma], [1000, docs]]) {
    tied.observe(Pressure.Warning, 0.9, [culprit], at(offset));
    tied.observe(Pressure.Normal, 0.5, [], at(offset + 60));
  }
  assert.equal(tied.summary(at(-1), at(3000)).usualSuspect, null);
});

test('the log keeps only its newest episodes', () => {
  const journal = new PressureJournal([], { mergeGap: 0, keep: 3 });
  for (let i = 0; i < 5; i++) {
    journal.observe(Pressure.Warning, 0.9, [], at(i * 100));
    journal.observe(Pressure.Normal, 0.5, [], at(i * 100 + 10));
  }
  assert.deepEqual(journal.episodes.map((e) => e.start), [at(200), at(300), at(400)]);
});

// MARK: Spike snapshots

test('a spike is saved for pressure or a pinned processor, at most every 15 minutes', () => {
  assert.deepEqual(spikes.reasons({ pressure: Pressure.Normal, cpu: 0.4 }), []);
  assert.deepEqual(spikes.reasons({ pressure: Pressure.Critical, cpu: 0.95 }), ['memory pressure critical', 'processor at 95%']);
  const why = ['memory pressure warning'];
  assert.equal(spikes.due(why, null, at(0)), true);
  assert.equal(spikes.due(why, at(0), at(60)), false);
  assert.equal(spikes.due(why, at(0), at(15 * 60)), true);
  assert.equal(spikes.due([], null, at(0)), false);
});

test('a snapshot names sites by host, never by page title or address', () => {
  const unit = {
    name: 'figma.com', ignoreKey: 'figma.com', type: 'renderer', memoryBytes: 900 * MB, cpu: 12,
    tabs: [{ id: 1, title: 'Secret roadmap – Figma', url: 'https://www.figma.com/design/abc/Secret-roadmap' }],
  };
  const snap = spikes.snapshotOf({ now: at(0), why: ['memory pressure warning'], pressure: 'Warning', memory: { capacity: 16 * 1024 * MB, availableCapacity: 1024 * MB }, chromeBytes: 900 * MB, cpu: 0.5, units: [unit] });
  const text = JSON.stringify(snap);
  assert.ok(!text.includes('Secret'));
  assert.ok(!text.includes('/design/'));
  assert.equal(snap.units[0].name, 'figma.com');
  assert.equal(snap.usedBytes, 15 * 1024 * MB);
  let kept = [];
  for (let i = 0; i < 25; i++) kept = spikes.keep(kept, { ...snap, at: String(i) });
  assert.equal(kept.length, spikes.KEEP);
  assert.equal(kept[0].at, '5');
});

// MARK: System CPU

test('CPU is the busy share of the time between two readings', () => {
  const info = (pairs) => ({ processors: pairs.map(([busy, idle]) => ({ usage: { user: busy, kernel: 0, idle, total: busy + idle } })) });
  const before = totalsOf(info([[100, 900], [200, 800]]));
  const after = totalsOf(info([[150, 950], [300, 800]]));
  // 50 + 100 busy over 100 + 100 elapsed.
  assert.equal(cpuBetween(before, after), 0.75);
  assert.equal(cpuBetween(null, after), null);
  assert.equal(cpuBetween(before, totalsOf(info([[1, 1]]))), null);
  assert.equal(cpuBetween(after, before), null);
});

// MARK: Freed so far

test('wins add up and start counting from the first one', () => {
  let wins = withDefaults(undefined);
  assert.ok(isEmpty(wins));
  wins = add(wins, { tabs: 0 }, at(0));
  assert.equal(wins.since, null);
  wins = add(wins, { tabs: 3, memoryBytes: 500 * MB }, at(10));
  wins = add(wins, { ends: 1, memoryBytes: 200 * MB }, at(20));
  wins = add(wins, { cacheClears: 1 }, at(30));
  assert.deepEqual(wins, { memoryBytes: 700 * MB, tabs: 3, ends: 1, cacheClears: 1, since: at(10) });
});

// MARK: Heavy apps for websites

test('the bundled heavy-apps sheet is a byte copy of the shared one', () => {
  assert.equal(read('../src/core/heavy-apps.json'), read('../../shared/heavy-apps/heavy-apps.json'));
});

test('web tips only come from tips the sheet words for the browser', () => {
  const apps = webApps(sheet);
  assert.ok(apps.length >= 8);
  for (const app of apps) for (const tip of webTips(app)) assert.ok(tip.body);
  // Slack's tip is a desktop menu, so the browser gets none.
  assert.deepEqual(webTips(apps.find((a) => a.id === 'slack')), []);
  assert.equal(webTips(apps.find((a) => a.id === 'figma')).length, 2);
});

test('tabs match by host and path, not by a page that mentions the app', () => {
  const apps = webApps(sheet);
  assert.equal(placeOf('https://www.figma.com/design/abc?node=1'), 'www.figma.com/design/abc');
  assert.equal(placeOf('chrome://settings'), '');
  assert.equal(appForTab({ url: 'https://www.figma.com/design/abc' }, apps)?.id, 'figma');
  assert.equal(appForTab({ url: 'https://www.figma.com/pricing' }, apps), null);
  assert.equal(appForTab({ url: 'https://example.com/figma.com/design/' }, apps)?.id, 'figma', 'a pattern is a plain substring, like the desktop sheets');
  assert.equal(appForTab({ url: 'https://docs.google.com/spreadsheets/d/1' }, apps)?.id, 'google-docs');
  assert.equal(appForTab({ url: 'http://localhost:8888/lab' }, apps)?.id, 'jupyter');
});

test('a process shares its memory evenly among its tabs, heaviest app first', () => {
  const tab = (id, url, extra = {}) => ({ id, url, active: false, discarded: false, ...extra });
  const units = [
    { memoryBytes: 900 * MB, tabs: [tab(1, 'https://www.figma.com/design/a'), tab(2, 'https://www.figma.com/design/b'), tab(3, 'https://news.example/')] },
    { memoryBytes: 300 * MB, tabs: [tab(4, 'https://docs.google.com/document/d/1', { active: true })] },
    { memoryBytes: 100 * MB, tabs: [tab(5, 'https://docs.google.com/document/d/2', { discarded: true })] },
  ];
  const found = heavySites(units, sheet);
  assert.deepEqual(found.map((e) => [e.app.id, e.memoryBytes / MB, e.tabs.length]), [['figma', 600, 2], ['google-docs', 400, 2]]);
  const docsEntry = found[1];
  assert.equal(docsEntry.asleep, 1);
  assert.deepEqual(sleepable(docsEntry), [], 'the tab you are on and one asleep already are left');
  assert.equal(glance(found[0]), '2 tabs · 2 tips');
  assert.equal(glance(docsEntry), '2 tabs · 1 asleep');
});

test('tab mode has no figures, so apps are ordered by open tabs', () => {
  const tab = (id, url) => ({ id, url, active: false, discarded: false });
  const units = [
    { memoryBytes: null, tabs: [tab(1, 'https://www.notion.so/a')] },
    { memoryBytes: null, tabs: [tab(2, 'https://docs.google.com/a')] },
    { memoryBytes: null, tabs: [tab(3, 'https://docs.google.com/b')] },
  ];
  assert.deepEqual(heavySites(units, sheet).map((e) => [e.app.id, e.memoryBytes]), [['google-docs', null], ['notion', null]]);
});

test('only sites from 1 GB get a row, unless Chrome gives no figures', () => {
  assert.equal(FLOOR_BYTES, 1073741824, 'the same floor as the Mac and Windows');
  assert.equal(heavyEnough({ memoryBytes: 1024 * MB }), true);
  assert.equal(heavyEnough({ memoryBytes: 1023 * MB }), false);
  assert.equal(heavyEnough({ memoryBytes: null }), true, 'tab mode keeps every site');
});

test('a tip shows in the browser only once it is confirmed there', () => {
  const app = { tips: [
    { kind: 'know', text: 'x', web: 'worded for the browser' },
    { kind: 'know', text: 'y', web: 'worded for the browser', checked: { web: { since: '1.6', source: 'vendor page' } } },
    { kind: 'know', text: 'z', web: 'worded for the browser', checked: { mac: { since: '1.6', source: 'vendor page' } } },
  ] };
  assert.equal(webTips(app).length, 1);
  for (const sheetApp of webApps(sheet)) for (const tip of webTips(sheetApp)) assert.ok(sheetApp.tips.find((t) => t.web === tip.body)?.checked?.web);
});

test('a site gets a row only once it is confirmed in the browser', () => {
  const canva = webApps(sheet).find((a) => a.id === 'canva');
  assert.equal(shownOnWeb(canva), false, 'Canva waits for a later release');
  assert.equal(shownOnWeb(webApps(sheet).find((a) => a.id === 'figma')), true);
  const tab = (id, url) => ({ id, url, active: false, discarded: false });
  const units = [{ memoryBytes: 2048 * MB, tabs: [tab(1, 'https://www.canva.com/design/abc/edit'), tab(2, 'https://www.figma.com/design/a')] }];
  assert.deepEqual(heavySites(units, sheet).map((e) => [e.app.id, e.memoryBytes / MB]), [['figma', 1024]], 'Canva keeps its share; it is not counted toward another app');
});
