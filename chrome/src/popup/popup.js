// The Ballast panel. Samples live while open: chrome.processes pushes a fresh
// snapshot about once a second, tabs are re-read on tab events, and system
// memory is polled every two seconds. Growth and idle history come from the
// service worker, which keeps sampling when the panel is closed.
//
// The layout follows Ballast's Memory tab: a pinned summary (number, meter and
// a gliding row of stat cards); then the chart and legend, "The move", "Last 24
// hours", "Who's eating RAM" and "Heavy apps", each header sticking while you
// scroll through its section.

import { advise } from '../core/advisor.js';
import { bytes, duration, percent, plural, rate } from '../core/fmt.js';
import { GrowthTracker } from '../core/growth.js';
import { categoryOf, discardableTabs, typeName } from '../core/model.js';
import { Pressure, pressureClass, pressureLabel } from '../core/pressure.js';
import { auditLine, everySiteExtensions } from '../core/extensions.js';
import { derive, loadSpec } from '../core/tuning.js';
import { cpuBetween } from '../core/cpu.js';
import { PressureJournal, dayLine, duration as episodeLength, isCritical } from '../core/journal.js';
import { glance, heavyEnough, heavySites, sleepable, webTips } from '../core/heavy.js';
import { isEmpty as noWins, withDefaults as winsOf } from '../core/wins.js';
import {
  GRACE_MS, buildSnapshot, clearCache, closeTabs, discardTabs, endProcess, faviconUrl, focusTab, freeUp,
  hasProcessesApi, loadHeavySheet, measure, readCpu, readMemory, readPrefs, readTabs, reclaimed, recordWin, savePrefs, winOf,
} from '../chrome.js';
import { icon, typeIcon } from './icons.js';

const $ = (id) => document.getElementById(id);
const WINDOW_MS = 30 * 60_000;
const MOVES_SHOWN = 3;
const CONFIRM_MS = 4000;
const SINGLE_GRACE_MS = 2500;
const MB = 1_048_576;
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const isMac = /Mac/i.test(navigator.userAgentData?.platform ?? navigator.platform);
const isPage = new URLSearchParams(location.search).has('page');
const reopenKeys = isMac ? '⌘⇧T' : 'Ctrl+Shift+T';
const DAY_MS = 86_400_000;
// The chart breaks its line where readings stop for longer than this, such as
// while Chrome was closed, instead of drawing a slope across the gap.
const GAP_MS = 90_000;
// Heavy apps: rest this long on a row to open it, and leave the section this
// long before the open row closes, so sweeping across rows doesn't flicker.
const OPEN_AFTER_MS = 350;
const CLOSE_AFTER_MS = 400;
const LOCAL_KEYS = ['history', 'journal', 'spikes', 'wins'];

const COLORS = {
  appMemory: 'var(--app-memory)',
  wired: 'var(--wired)',
  track: 'var(--track)',
  warning: 'var(--warning)',
  critical: 'var(--critical)',
};

// Lines and dots on the graph: the same hues, shaded to clear 3:1 on the panel.
const MARKS = {
  appMemory: 'var(--accent-mark)',
  warning: 'var(--warning-mark)',
  critical: 'var(--critical-mark)',
};

const state = {
  live: hasProcessesApi(),
  processes: null,
  stale: false,
  tabs: [],
  memory: null,
  prefs: null,
  session: {},
  /** Kept across Chrome restarts: the chart, the pressure log, spike snapshots and wins. */
  local: {},
  cpuTotals: null,
  cpu: null,
  heavySheet: null,
  heavyOpen: null,
  showDay: false,
  statsAtEnd: false,
  pane: 'memory',
  filter: 'all',
  query: '',
  expanded: new Set(),
  armed: new Map(),
  busy: new Set(),
  showAllMoves: false,
  confirmingRoom: false,
  hovering: false,
  order: [],
  snapshot: null,
  advice: null,
  units: new Map(),
  updatedAt: null,
};

// MARK: DOM helpers

function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs)) {
    if (value == null || value === false) continue;
    if (key === 'class') node.className = value;
    else if (key === 'text') node.textContent = value;
    else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else node.setAttribute(key, value === true ? '' : value);
  }
  for (const child of children.flat()) {
    if (child == null || child === false) continue;
    node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return node;
}

/** Keyed list update: reuses each node by key so hover, focus and a click in
 *  progress survive the once-a-second refresh. */
function reconcile(container, items, keyOf, create, update) {
  const existing = new Map();
  for (const child of container.children) if (child.dataset.key) existing.set(child.dataset.key, child);
  let previous = null;
  for (const item of items) {
    const key = keyOf(item);
    let node = existing.get(key);
    if (node) existing.delete(key);
    else {
      node = create(item);
      node.dataset.key = key;
    }
    update(node, item);
    const expected = previous ? previous.nextSibling : container.firstChild;
    if (node !== expected) container.insertBefore(node, expected);
    previous = node;
  }
  for (const node of existing.values()) node.remove();
  for (const child of [...container.children]) if (!child.dataset.key) child.remove();
}

function setText(node, text) {
  if (node.textContent !== text) node.textContent = text;
}

/** Replaces a node's children only when the signature changes. */
function patch(node, sig, build) {
  if (node.dataset.sig === sig) return;
  node.dataset.sig = sig;
  node.replaceChildren(...[build()].flat().filter((c) => c != null && c !== false));
}

/** AppIcon: the site's favicon, or a symbol on a small rounded tile. */
function appIcon(unit) {
  if (unit.type === 'browser' || unit.isSelf) {
    return el('span', { class: 'app-icon' }, el('img', { src: '../../icons/icon32.png', alt: '' }));
  }
  const url = unit.tabs[0]?.url;
  return url ? faviconIcon(url) : el('span', { class: 'app-icon glyph' }, icon(typeIcon(unit.type)));
}

function faviconIcon(url) {
  const src = faviconUrl(url);
  if (!src) return el('span', { class: 'app-icon glyph' }, icon('globe'));
  const holder = el('span', { class: 'app-icon' });
  const img = el('img', { src, alt: '', loading: 'lazy' });
  img.addEventListener('error', () => {
    holder.className = 'app-icon glyph';
    holder.replaceChildren(icon('globe'));
  }, { once: true });
  holder.append(img);
  return holder;
}

function iconSig(unit) {
  if (unit.type === 'browser' || unit.isSelf) return 'logo';
  return unit.tabs[0]?.url ? `f:${unit.tabs[0].url}` : `t:${unit.type}`;
}

function clock(at) {
  return new Date(at).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
}

// MARK: Toast (ToastBar: a tinted bar above the tabs)

let toastTimer = 0;
function toast(message, { kind = 'check', undo } = {}) {
  const node = $('toast');
  const tone = kind === 'alert' ? 'bad' : kind === 'info' ? 'neutral' : 'good';
  node.className = `toast ${tone}`;
  // replaceChildren would print a null as the text "null", so leave it out.
  node.replaceChildren(...[
    el('i', { class: 'dot' }),
    el('span', { class: 'message', text: message }),
    undo ? el('button', { class: 'quiet', type: 'button', onclick: () => { undo(); hideToast(); } }, 'Undo') : null,
    el('button', { class: 'close', type: 'button', 'aria-label': 'Dismiss', onclick: hideToast }, icon('x')),
  ].filter(Boolean));
  node.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(hideToast, undo ? 6000 : 4500);
}

function hideToast() {
  $('toast').hidden = true;
}

// MARK: Data

let frame = 0;
let lastRender = 0;
function schedule() {
  if (frame) return;
  const wait = Math.max(0, 350 - (performance.now() - lastRender));
  frame = setTimeout(() => {
    frame = 0;
    lastRender = performance.now();
    render();
  }, wait);
}

async function loadTabs() {
  state.tabs = await readTabs(state.session.lastActive ?? {});
  schedule();
}

let tabsTimer = 0;
function queueTabs() {
  clearTimeout(tabsTimer);
  tabsTimer = setTimeout(loadTabs, 120);
}

async function loadMemory() {
  const [memory, totals] = await Promise.all([readMemory(), readCpu()]);
  state.memory = memory;
  const cpu = cpuBetween(state.cpuTotals, totals);
  if (cpu != null) state.cpu = cpu;
  if (totals) state.cpuTotals = totals;
  schedule();
}

function currentUnit(key) {
  return state.units.get(key) ?? null;
}

function refreshSoon() {
  queueTabs();
  chrome.runtime.sendMessage({ type: 'tick' }).catch(() => {});
}

// MARK: Render

function render() {
  if (!state.prefs) return;
  const waiting = state.live && !state.processes;
  const snapshot = buildSnapshot({ processes: state.live ? state.processes : null, tabs: state.tabs, memory: state.memory });
  const growth = GrowthTracker.fromJSON(state.session.growth);
  const advice = waiting ? { system: [], apps: [] } : advise({ ...snapshot, growth, prefs: state.prefs, now: Date.now() });

  state.snapshot = snapshot;
  state.advice = advice;
  state.units = new Map(snapshot.units.map((u) => [u.key, u]));

  renderSummary(snapshot, waiting);
  $('mode-notice').hidden = waiting || snapshot.mode !== 'tabs' || !!state.prefs.noticeHidden;
  renderMoves(advice, waiting);
  renderDay();
  renderList(snapshot, growth, waiting);
  renderHeavy(snapshot);
  setText($('foot'), waiting ? 'Connecting' : state.stale ? 'Last sample' : state.updatedAt ? clock(state.updatedAt) : '');
}

function renderSummary(s, waiting) {
  const m = s.memory;
  const total = m?.capacity ?? 0;
  const available = m?.availableCapacity ?? 0;
  const used = Math.max(total - available, 0);
  const openTabs = s.tabs.filter((t) => !t.discarded).length;
  const pc = pressureClass(s.pressure);

  $('pressure-pill').className = `status ${pc}`;
  setText($('pressure-label'), pressureLabel(s.pressure));

  let segments;
  let legend;
  let stats;
  if (s.chromeBytes != null) {
    setText($('summary-title'), 'Chrome');
    setText($('hero-value'), bytes(s.chromeBytes));
    setText($('hero-caption'), `in ${plural(s.units.length, 'process', 'processes')}`);
    const other = Math.max(used - s.chromeBytes, 0);
    segments = [[COLORS.appMemory, s.chromeBytes], [COLORS.wired, other]];
    legend = [
      [COLORS.appMemory, 'Chrome', bytes(s.chromeBytes)],
      [COLORS.wired, 'Other apps', bytes(other)],
      [COLORS.track, 'Free', bytes(available)],
      [COLORS.track, 'Total', bytes(total)],
    ];
    // Chrome reports each process as a share of one core; the note shows
    // Chrome's share of the whole machine next to the system figure.
    const cores = navigator.hardwareConcurrency || 1;
    const chromeCpu = Math.min(s.units.reduce((sum, u) => sum + (u.cpu ?? 0), 0) / cores, 100);
    const extensions = s.units.filter((u) => u.type === 'extension').length;
    stats = [
      systemCard(s, used, total),
      cpuCard(`Chrome ${Math.round(chromeCpu)}%`),
      tabsCard(s, openTabs),
      idleCard(s),
      { label: 'Processes', value: String(s.units.length), note: extensions ? plural(extensions, 'extension') : 'no extensions' },
    ];
  } else {
    setText($('summary-title'), 'Memory');
    setText($('hero-value'), total ? bytes(used) : '—');
    setText($('hero-caption'), waiting ? 'Reading Chrome processes' : total ? `of ${bytes(total)} in use` : '');
    segments = [[COLORS.appMemory, used]];
    legend = [
      [COLORS.appMemory, 'In use', bytes(used)],
      [COLORS.track, 'Free', bytes(available)],
    ];
    stats = [systemCard(s, used, total), cpuCard(`on ${navigator.hardwareConcurrency || 1} cores`), tabsCard(s, openTabs), idleCard(s)];
  }

  patch($('meter'), segments.map(([c, v]) => `${c}${Math.round(v / MB)}`).join('|') + total, () =>
    segments.map(([color, value]) => el('i', { style: `background:${color};width:${total ? (value / total) * 100 : 0}%` })));

  patch($('legend'), legend.map((l) => l.join(':')).join('|'), () => legend.map(([color, label, value]) =>
    el('span', { class: 'legend-item' }, el('i', { class: 'dot', style: `background:${color}` }), el('span', { class: 'label', text: label }), el('span', { text: value }))));

  patch($('stats'), JSON.stringify(stats), () => stats.map((st) =>
    el('div', { class: `card stat${st.warn ? ' warn' : ''}`, title: `${st.label}: ${st.value} ${st.note}` },
      el('div', { class: 'stat-label', text: st.label }),
      el('div', { class: 'stat-line' },
        el('span', { class: 'stat-value', text: st.value }),
        el('span', { class: 'stat-note', text: st.note })))));
  placeStats();

  renderChart(s);
}

function systemCard(s, used, total) {
  return { label: 'System', value: total ? percent(used / total) : '—', note: total ? `of ${bytes(total)}` : '', warn: s.pressure > Pressure.Normal };
}

/** The whole machine's processor, from chrome.system.cpu, on every channel. */
function cpuCard(note) {
  const cpu = state.cpu ?? state.local.history?.at(-1)?.cpu ?? null;
  return { label: 'CPU', value: cpu == null ? '—' : percent(cpu), note: cpu == null ? 'measuring' : note, warn: (cpu ?? 0) >= 0.85 };
}

function tabsCard(s, openTabs) {
  return { label: 'Tabs', value: String(openTabs), note: s.discardedCount ? `${s.discardedCount} asleep` : 'none asleep' };
}

function idleCard(s) {
  const idleMs = state.prefs.idleMinutes * 60_000;
  const now = Date.now();
  const idle = s.tabs.filter((t) => !t.discarded && !t.active && t.lastTouched != null && now - t.lastTouched >= idleMs).length;
  return { label: 'Idle', value: String(idle), note: `over ${state.prefs.idleMinutes} min` };
}

/** Moves the stat row to its start or its far end; the fade marks the side with more. */
function placeStats() {
  const row = $('stats-row');
  const overflow = Math.max($('stats').scrollWidth - row.clientWidth, 0);
  if (!overflow) state.statsAtEnd = false;
  $('stats').style.transform = state.statsAtEnd ? `translateX(${-overflow}px)` : '';
  row.classList.toggle('more-end', overflow > 0 && !state.statsAtEnd);
  row.classList.toggle('more-start', overflow > 0 && state.statsAtEnd);
}

function glideStats(toEnd) {
  if (state.statsAtEnd === toEnd) return;
  state.statsAtEnd = toEnd;
  placeStats();
}

/** HistoryChart from the Mac app: each segment filled at 16% of its tint and
 *  stroked at 1.5 pt, the tint following memory pressure, with a dot on the
 *  latest sample. Scales to its own range so a quiet line still shows shape. */
function renderChart(s) {
  const svg = $('graph');
  const width = svg.clientWidth || 372;
  const height = 40;
  const now = Date.now();
  const useChrome = s.chromeBytes != null;
  const points = (state.local.history ?? []).filter((p) => p.t >= now - WINDOW_MS && p.total);
  if (s.memory?.capacity) {
    points.push({ t: now, total: s.memory.capacity, available: s.memory.availableCapacity, chrome: s.chromeBytes, pressure: s.pressure });
  }
  const series = points
    .filter((p) => !useChrome || p.chrome != null)
    .map((p) => ({ t: p.t, f: (useChrome ? p.chrome : p.total - p.available) / p.total, bytes: useChrome ? p.chrome : p.total - p.available, pressure: p.pressure }));

  // As on the Mac: at least three readings over 20 seconds, or the placeholder
  // holds the chart's place so nothing below jumps when it arrives.
  const chartable = series.length >= 3 && series.at(-1).t - series[0].t >= 20_000;
  $('chart').hidden = !chartable;
  $('chart-wait').hidden = chartable;
  if (!chartable) return;

  const first = series[0];
  const last = series[series.length - 1];
  const span = Math.max(last.t - first.t, 1);
  const values = series.map((p) => p.f);
  const low = Math.min(...values);
  const high = Math.max(...values);
  const pad = Math.max((high - low) * 0.25, 0.02);
  const lower = Math.max(low - pad, 0);
  const upper = Math.min(high + pad, 1);
  const pos = (p) => [
    (width * (p.t - first.t)) / span,
    3 + (height - 6) * (1 - Math.min(Math.max((p.f - lower) / (upper - lower), 0), 1)),
  ];
  const tone = (pressure) => (pressure === Pressure.Critical ? 'critical' : pressure > Pressure.Normal ? 'warning' : 'appMemory');

  let shapes = '';
  for (let i = 1; i < series.length; i++) {
    if (series[i].t - series[i - 1].t > GAP_MS) continue;
    const [ax, ay] = pos(series[i - 1]);
    const [bx, by] = pos(series[i]);
    const t = tone(series[i].pressure);
    shapes += `<path d="M${ax.toFixed(1)},${height} L${ax.toFixed(1)},${ay.toFixed(1)} L${bx.toFixed(1)},${by.toFixed(1)} L${bx.toFixed(1)},${height} Z" fill="${COLORS[t]}" fill-opacity="0.16"/>`;
    shapes += `<path d="M${ax.toFixed(1)},${ay.toFixed(1)} L${bx.toFixed(1)},${by.toFixed(1)}" stroke="${MARKS[t]}" stroke-width="1.5" stroke-linecap="round" fill="none"/>`;
  }
  const [ex, ey] = pos(last);
  shapes += `<circle cx="${ex.toFixed(1)}" cy="${ey.toFixed(1)}" r="3" fill="${MARKS[tone(last.pressure)]}"/>`;
  svg.setAttribute('viewBox', `0 0 ${width} ${height}`);
  svg.innerHTML = shapes;

  const peak = series.reduce((a, b) => (b.f > a.f ? b : a));
  setText($('graph-start'), `Last ${duration(span)}`);
  setText($('graph-peak'), `Peak ${useChrome ? bytes(peak.bytes) : percent(peak.f)} at ${clock(peak.t)}`);
}

// MARK: The move

function renderMoves(advice, waiting) {
  const shown = state.showAllMoves ? advice.apps : advice.apps.slice(0, MOVES_SHOWN);
  const items = [
    ...advice.system.map((a) => ({ kind: 'system', a })),
    ...shown.map((a) => ({ kind: 'app', a })),
  ];
  if (!items.length) items.push({ kind: waiting ? 'waiting' : 'calm', a: { id: waiting ? 'waiting' : 'calm' } });

  reconcile($('moves'), items, (item) => item.a.id, createMove, updateMove);

  const more = $('more-moves');
  more.hidden = advice.apps.length <= MOVES_SHOWN;
  setText(more, state.showAllMoves ? 'Show fewer' : `Show ${advice.apps.length - MOVES_SHOWN} more`);

  const targets = shown.filter((a) => a.action === 'discard');
  const reclaim = targets.reduce((sum, a) => sum + (a.reclaimBytes ?? 0), 0);
  const cta = $('make-room');
  if (!cta.classList.contains('busy')) {
    cta.hidden = !targets.length;
    setText($('make-room-meta'), reclaim ? bytes(reclaim) : '');
  }
  if (!targets.length) state.confirmingRoom = false;
  $('room-confirm').hidden = !state.confirmingRoom;
  if (state.confirmingRoom) {
    const tabs = targets.reduce((n, a) => n + discardableTabs(currentUnit(a.unitKey) ?? { tabs: [] }).length, 0);
    setText($('room-title'), `Discard ${plural(tabs, 'tab')}?`);
    setText($('room-note'), `They stay in the tab strip and reload when you click them.${reclaim ? ` About ${bytes(reclaim)} comes back.` : ''}`);
    setText($('room-go'), `Discard ${tabs}${reclaim ? ` · ${bytes(reclaim)}` : ''}`);
  }
}

function createMove(item) {
  if (item.kind === 'calm' || item.kind === 'waiting') return el('div', { class: 'calm' });
  const node = el('article', { class: 'move' },
    el('i', { class: 'dot' }),
    el('div', { class: 'move-text' }, el('h3'), el('p')),
    el('div', { class: 'move-actions' }));
  node.addEventListener('contextmenu', (event) => {
    const unit = currentUnit(node.dataset.unit);
    if (unit) openMenu(event, unit);
  });
  return node;
}

function updateMove(node, item) {
  if (item.kind === 'calm' || item.kind === 'waiting') {
    const p = state.prefs;
    const mode = state.snapshot.mode;
    node.classList.toggle('waiting', item.kind === 'waiting');
    patch(node, `${item.kind}|${p.idleMinutes}|${p.heavyMB}|${mode}`, () => [
      el('i', { class: 'dot' }),
      el('div', { class: 'calm-text' },
        el('strong', { text: item.kind === 'waiting' ? 'Sizing up Chrome' : 'Nothing to cut right now' }),
        el('span', {
          text: item.kind === 'waiting' ? 'Reading every process.'
            : mode === 'processes'
              ? `Ballast flags tabs idle for ${p.idleMinutes} min, anything over ${bytes(p.heavyMB * MB)}, and anything that keeps growing.`
              : `Ballast flags tabs you've left alone for ${p.idleMinutes} min.`,
        })),
    ]);
    return;
  }

  const a = item.a;
  node.className = `move sev-${a.severity}`;
  node.dataset.unit = a.unitKey ?? '';
  const [, text, actions] = node.children;
  const [title, detail] = text.children;
  setText(title, a.headline);
  setText(detail, a.detail);

  const key = a.unitKey;
  patch(actions, `${a.action}|${state.armed.has(`end:${key}`)}|${state.armed.has(`close:${key}`)}|${state.busy.has(key)}`, () => moveButtons(a));
}

function moveButtons(a) {
  if (a.action === 'none' || !a.unitKey) return [];
  const key = a.unitKey;
  const busy = state.busy.has(key);
  // One quiet action per row, as in the Mac app. "Never suggest" is in the
  // right-click menu, the way Ballast offers it.
  const out = [];
  if (a.action === 'discard') {
    out.push(el('button', { class: `quiet tint-blue btn-primary${busy ? ' busy' : ''}`, type: 'button', onclick: () => doDiscardUnit(key) },
      busy ? 'Discarding…' : 'Discard'));
  } else if (a.action === 'end') {
    out.push(endButton(key, 'End'));
  } else if (a.action === 'close') {
    const armed = state.armed.has(`close:${key}`);
    out.push(el('button', { class: `quiet tint-red btn-danger${armed ? ' armed' : ''}`, type: 'button', onclick: () => doCloseUnit(key) },
      armed ? 'Close it?' : 'Close'));
  }
  return out;
}

function endButton(key, label = 'End process') {
  const unit = currentUnit(key);
  const armed = state.armed.has(`end:${key}`);
  const busy = state.busy.has(key);
  const text = busy ? 'Ending…' : armed ? (unit?.essential ? 'End? Chrome restarts it' : 'End it?') : label;
  return el('button', { class: `quiet tint-red btn-danger${armed ? ' armed' : ''}${busy ? ' busy' : ''}`, type: 'button', onclick: () => doEnd(key) }, text);
}

// MARK: Last 24 hours

function renderDay() {
  const now = Date.now();
  const journal = PressureJournal.fromJSON(state.local.journal);
  const day = journal.summary(now - DAY_MS, now);
  $('day-section').hidden = !day;
  if (!day) return;
  setText($('day-line'), dayLine(day, duration));

  const spikes = state.local.spikes ?? [];
  const save = $('spikes-save');
  save.hidden = spikes.length === 0;
  setText(save, `Save ${spikes.length} ${spikes.length === 1 ? 'snapshot' : 'snapshots'} of what was running`);

  $('day-toggle').setAttribute('aria-expanded', String(state.showDay));
  const list = $('episodes');
  list.hidden = !state.showDay;
  if (!state.showDay) return;
  const recent = journal.recent(now).reverse().slice(0, 6);
  // Re-drawn once a minute at most, so an open episode's length keeps up.
  patch(list, `${JSON.stringify(recent)}|${Math.floor(now / 60_000)}`, () => recent.map((e) => {
    const top = e.culprits[0];
    return el('div', { class: `episode${isCritical(e) ? ' critical' : ''}` },
      el('i', { class: 'dot' }),
      el('span', { class: 'when', text: clock(e.start) }),
      el('span', { class: 'long', text: duration(episodeLength(e, now)) }),
      el('span', { class: 'who', text: top ? `${top.name} at ${bytes(top.bytes)}` : '' }),
      e.end == null ? el('span', { class: 'now', text: 'now' }) : el('span'));
  }));
}

/** Spike snapshots as one JSON file, the way the Mac app keeps them in a folder.
 *  Names and figures only: sites by host, never a page title or address. */
function saveSpikes() {
  const blob = new Blob([JSON.stringify(state.local.spikes ?? [], null, 2)], { type: 'application/json' });
  const url = URL.createObjectURL(blob);
  const link = el('a', { href: url, download: `ballast-spikes-${new Date().toISOString().slice(0, 10)}.json` });
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

// MARK: Heavy apps

let heavyTimer = 0;
let heavyEntries = new Map();

function renderHeavy(snapshot) {
  const sites = state.heavySheet ? heavySites(snapshot.units, state.heavySheet).filter(heavyEnough) : [];
  heavyEntries = new Map(sites.map((e) => [e.app.id, e]));
  $('heavy-section').hidden = sites.length === 0;
  if (state.heavyOpen && !heavyEntries.has(state.heavyOpen)) state.heavyOpen = null;
  reconcile($('heavy'), sites, (e) => e.app.id, createHeavy, updateHeavy);
}

function createHeavy() {
  // The Close slot sits beside the head, not in it: a button can't hold a button.
  // It opens on hover, as the Mac's Quit slot does.
  const row = el('div', { class: 'heavy-row' },
    el('div', { class: 'heavy-bar' },
      el('button', { class: 'heavy-head', type: 'button', 'aria-expanded': 'false' },
        el('span', { class: 'chevron' }, icon('chevron')),
        el('span', { class: 'heavy-icon' }),
        el('span', { class: 'heavy-title' }, el('strong'), el('span')),
        el('span', { class: 'number' })),
      el('span', { class: 'heavy-quit' },
        el('button', { class: 'quiet tint-red', type: 'button', onclick: () => closeApp(row.dataset.key) }, 'Close'))),
    el('div', { class: 'unfold' }, el('div', {}, el('div', { class: 'heavy-detail' }))));
  const head = row.querySelector('.heavy-head');
  head.addEventListener('pointerenter', () => settleHeavy(row.dataset.key, OPEN_AFTER_MS));
  head.addEventListener('click', () => {
    clearTimeout(heavyTimer);
    setHeavyOpen(state.heavyOpen === row.dataset.key ? null : row.dataset.key);
  });
  return row;
}

function updateHeavy(node, entry) {
  const id = entry.app.id;
  const open = state.heavyOpen === id;
  node.classList.toggle('open', open);
  const [bar, unfold] = node.children;
  const [head, slot] = bar.children;
  head.setAttribute('aria-expanded', String(open));
  const quitKey = `quit:${id}`;
  const quitArmed = state.armed.has(quitKey);
  const quit = slot.firstChild;
  slot.classList.toggle('shown', quitArmed || state.busy.has(quitKey));
  quit.classList.toggle('armed', quitArmed);
  quit.disabled = state.busy.has(quitKey);
  setText(quit, quitArmed ? 'Sure?' : 'Close');
  quit.setAttribute('aria-label', quitArmed
    ? `Close ${plural(entry.tabs.length, 'tab')} of ${entry.app.name}? Click again to close.`
    : `Close ${entry.app.name}'s ${plural(entry.tabs.length, 'tab')}`);
  head.setAttribute('aria-label', `${entry.app.name}, ${glance(entry)}. ${open ? 'Hides' : 'Shows'} what helps.`);
  const [, iconSlot, title, number] = head.children;
  const url = entry.tabs[0]?.url ?? '';
  patch(iconSlot, url ? new URL(url).host : '', () => (url ? faviconIcon(url) : el('span', { class: 'app-icon glyph' }, icon('globe'))));
  setText(title.children[0], entry.app.name);
  setText(title.children[1], glance(entry));
  setText(number, entry.memoryBytes != null ? bytes(entry.memoryBytes) : '');

  const tips = webTips(entry.app);
  const asleepable = sleepable(entry).length;
  const armed = state.armed.has(`sleep:${id}`);
  const detail = unfold.querySelector('.heavy-detail');
  patch(detail, JSON.stringify([tips, asleepable, armed, state.busy.has(`sleep:${id}`)]), () => [
    ...tips.map((tip) => el('div', { class: 'tip' },
      tip.kind === 'show' ? el('strong', { text: tip.title }) : null,
      el('span', { text: tip.body }),
      tip.warning ? el('span', { class: 'warning', text: tip.warning }) : null)),
    el('div', { class: 'heavy-actions' },
      asleepable ? el('button', {
        class: `quiet tint-blue${armed ? ' armed-blue' : ''}`, type: 'button',
        onclick: () => sleepApp(id),
      }, armed ? `Sleep ${plural(asleepable, 'tab')}? They reload when clicked` : `Put ${plural(asleepable, 'tab')} to sleep`) : null,
      entry.tabs[0] ? el('button', { class: 'quiet', type: 'button', onclick: () => focusTab(entry.tabs[0]) }, entry.tabs.length > 1 ? 'Go to first tab' : 'Go to tab') : null),
  ]);
}

function settleHeavy(key, wait) {
  clearTimeout(heavyTimer);
  if (key === state.heavyOpen) return;
  heavyTimer = setTimeout(() => setHeavyOpen(key), wait);
}

function setHeavyOpen(key) {
  state.heavyOpen = key;
  for (const row of $('heavy').children) {
    const open = row.dataset.key === key;
    row.classList.toggle('open', open);
    row.querySelector('.heavy-head').setAttribute('aria-expanded', String(open));
  }
}

/** One click arms it, the second puts the app's other tabs to sleep: the confirm
 *  every one-click fix in Heavy apps asks for. */
async function sleepApp(id) {
  const armKey = `sleep:${id}`;
  if (!state.armed.has(armKey)) return arm(armKey);
  disarm(armKey);
  const entry = heavyEntries.get(id);
  if (!entry) return;
  setBusy(armKey, true);
  try {
    const result = await discardTabs(sleepable(entry).map((t) => t.id));
    const count = result.discarded.length;
    await recordWin({ tabs: count });
    if (count) toast(`Put ${plural(count, 'tab')} of ${entry.app.name} to sleep. They reload when you click them.`);
    else toast(`Chrome wouldn't put ${entry.app.name}'s tabs to sleep right now.`, { kind: 'alert' });
  } finally {
    setBusy(armKey, false);
    refreshSoon();
  }
}

/** One click arms it, the second closes every tab of the app. The tabs come back
 *  with Chrome's reopen keys. */
async function closeApp(id) {
  const armKey = `quit:${id}`;
  if (!state.armed.has(armKey)) return arm(armKey);
  disarm(armKey);
  const entry = heavyEntries.get(id);
  if (!entry) return;
  setBusy(armKey, true);
  try {
    const closed = await closeTabs(entry.tabs.map((t) => t.id));
    toast(`Closed ${plural(closed, 'tab')} of ${entry.app.name}. ${reopenKeys} brings ${closed === 1 ? 'it' : 'them'} back.`);
  } finally {
    setBusy(armKey, false);
    refreshSoon();
  }
}

// MARK: Who's eating RAM

function matches(unit, query) {
  if (!query) return true;
  const haystack = [unit.name, unit.label, ...unit.others, ...unit.tabs.flatMap((t) => [t.title, t.host])].join(' ').toLowerCase();
  return haystack.includes(query);
}

function sortUnits(units, mode) {
  if (mode === 'tabs') {
    const now = Date.now();
    const idle = (u) => {
      const t = u.tabs[0];
      if (t.discarded) return -2;
      if (t.active && !t.minimized) return -1;
      return now - (t.lastTouched ?? now);
    };
    return units.sort((a, b) => idle(b) - idle(a));
  }
  return units.sort((a, b) => (b.memoryBytes ?? -1) - (a.memoryBytes ?? -1));
}

function renderList(s, growth, waiting) {
  const list = $('list');
  const tabsMode = s.mode === 'tabs';
  setText($('list-title'), tabsMode ? 'Tabs' : "Who's eating RAM");
  $('filters').hidden = tabsMode;

  if (waiting) {
    if (!list.querySelector('.skeleton')) list.replaceChildren(...Array.from({ length: 6 }, () => el('div', { class: 'skeleton' })));
    $('list-empty').hidden = true;
    return;
  }

  const counts = { all: s.units.length, tabs: 0, extensions: 0, other: 0 };
  for (const unit of s.units) counts[categoryOf(unit)]++;
  for (const button of $('filters').children) {
    const filter = button.dataset.filter;
    button.setAttribute('aria-selected', String(filter === state.filter));
    let n = button.querySelector('.n');
    if (!n) {
      n = el('span', { class: 'n' });
      button.append(n);
    }
    setText(n, String(counts[filter]));
  }

  const filter = tabsMode ? 'all' : state.filter;
  let units = s.units.filter((u) => (filter === 'all' || categoryOf(u) === filter) && matches(u, state.query));
  units = sortUnits(units, s.mode);

  // Freeze the order under the pointer so a row doesn't move out from under a click.
  if (state.hovering && state.order.length) {
    const rank = new Map(state.order.map((key, i) => [key, i]));
    units.sort((a, b) => (rank.get(a.key) ?? 1e9) - (rank.get(b.key) ?? 1e9));
  }
  state.order = units.map((u) => u.key);

  const maxMem = Math.max(MB, ...units.map((u) => u.memoryBytes ?? 0));
  const growthBps = (state.prefs.growthMBPerMinute * MB) / 60;
  const ctx = { maxMem, growth, growthBps, now: Date.now(), mode: s.mode };

  reconcile(list, units, (u) => u.key, createRow, (node, unit) => updateRow(node, unit, ctx));
  $('list-empty').hidden = units.length > 0;
}

function createRow() {
  const row = el('div', { class: 'row', role: 'listitem' });
  const main = el('div', { class: 'row-main', role: 'button', tabindex: '0', 'aria-expanded': 'false' },
    el('span', { class: 'icon-slot' }),
    el('span', { class: 'row-text' },
      el('span', { class: 'row-name' }, el('span', { class: 'row-title' })),
      el('span', { class: 'row-sub' })),
    el('span', { class: 'row-cpu' }),
    el('span', { class: 'row-size' }, el('span', { class: 'row-mem' }), el('span', { class: 'row-bar' }, el('i'))),
    el('span', { class: 'trailing' }));
  main.addEventListener('click', (event) => {
    if (event.target.closest('button')) return;
    toggle(row.dataset.key);
  });
  main.addEventListener('keydown', (event) => {
    if ((event.key === 'Enter' || event.key === ' ') && event.target === main) {
      event.preventDefault();
      toggle(row.dataset.key);
    }
  });
  main.addEventListener('contextmenu', (event) => {
    const unit = currentUnit(row.dataset.key);
    if (unit) openMenu(event, unit);
  });
  row.append(main);
  return row;
}

function idleText(tab, now) {
  if (tab.discarded) return 'asleep';
  if (tab.active && !tab.minimized) return tab.focused ? "you're here" : 'on screen';
  if (tab.lastTouched == null) return '';
  return `idle ${duration(now - tab.lastTouched)}`;
}

function updateRow(row, unit, ctx) {
  const open = state.expanded.has(unit.key);
  row.classList.toggle('open', open);
  const main = row.firstElementChild;
  main.setAttribute('aria-expanded', String(open));
  const [slot, text, cpu, size, trailing] = main.children;
  const [name, sub] = text.children;
  const title = name.firstElementChild;
  const [mem, bar] = size.children;

  patch(slot, iconSig(unit), () => appIcon(unit));

  const growthRate = ctx.growth.growthRate(unit.key);
  const leaking = growthRate != null && growthRate >= ctx.growthBps;
  const tab = unit.tabs[0];
  const titleText = unit.tabs.length ? tab.title : unit.name;
  setText(title, titleText);
  title.title = titleText;

  const ignored = !unit.essential && state.prefs.ignored.some((n) => n.toLowerCase() === (unit.ignoreKey ?? '').toLowerCase());
  const bell = name.querySelector('svg');
  if (ignored && !bell) name.append(icon('bellOff'));
  if (!ignored && bell) bell.remove();

  // The subtitle, as in AppRow: what it is, and growth in the warning colour.
  let subText;
  if (leaking) subText = `growing ${rate(growthRate)}`;
  else if (ctx.mode === 'tabs') subText = [tab.host, idleText(tab, ctx.now)].filter(Boolean).join(' · ');
  else if (unit.tabs.length > 1) subText = `${plural(unit.tabs.length, 'tab')} · ${unit.name}`;
  else if (unit.tabs.length) subText = unit.tabs.some((t) => t.focused) ? `${unit.name} · you're here` : unit.name;
  else subText = unit.isSelf ? 'Ballast' : unit.label || typeName(unit.type);
  setText(sub, subText);
  sub.classList.toggle('leak', leaking);

  const hotCpu = (unit.cpu ?? 0) >= 15;
  setText(cpu, hotCpu ? `${Math.round(unit.cpu)}% CPU` : '');
  cpu.classList.toggle('hot', (unit.cpu ?? 0) >= 90);

  if (ctx.mode === 'tabs') {
    mem.className = 'row-mem dim';
    setText(mem, tab.discarded ? 'Asleep' : '');
    bar.hidden = true;
  } else {
    mem.className = 'row-mem';
    setText(mem, bytes(unit.memoryBytes));
    bar.hidden = false;
    bar.className = `row-bar${unit.essential ? ' essential' : ''}${leaking ? ' leak' : ''}`;
    bar.firstChild.style.width = `${Math.max(((unit.memoryBytes ?? 0) / ctx.maxMem) * 100, 6)}%`;
  }

  updateTrailing(trailing, unit);

  let detail = row.querySelector('.row-detail');
  if (!open) {
    detail?.remove();
    return;
  }
  if (!detail) {
    detail = el('div', { class: 'row-detail' });
    row.append(detail);
  }
  patch(detail, JSON.stringify([
    unit.tabs.map((t) => [t.id, t.title, t.discarded, t.active, t.focused, t.pinned, t.audible, idleText(t, ctx.now)]),
    unit.others, unit.osProcessId, unit.cpu?.toFixed(0), ignored,
    state.armed.has(`end:${unit.key}`), state.busy.has(unit.key),
  ]), () => detailContent(unit, ctx, ignored));
}

/** The 48 pt trailing slot: "system" for what Chrome needs, otherwise the
 *  row's one action, shown on hover like Quit in the Mac app. */
function updateTrailing(trailing, unit) {
  const discardable = discardableTabs(unit).length > 0;
  const armed = state.armed.has(`end:${unit.key}`);
  const busy = state.busy.has(unit.key);
  patch(trailing, `${unit.essential}|${discardable}|${unit.canEnd}|${armed}|${busy}`, () => {
    if (unit.essential || unit.isSelf) return el('span', { class: 'system', text: unit.isSelf ? 'this' : 'system' });
    if (discardable) {
      return el('button', { class: `quiet tint-blue${busy ? ' busy' : ''}`, type: 'button', onclick: () => doDiscardUnit(unit.key) }, busy ? '…' : 'Discard');
    }
    if (unit.canEnd) return endButton(unit.key, 'End');
    return null;
  });
}

function detailContent(unit, ctx, ignored) {
  const parts = [];
  if (unit.tabs.length) {
    parts.push(el('div', {}, unit.tabs.map((tab) => tabLine(tab, ctx))));
  }
  if (unit.others.length) {
    const shown = unit.others.slice(0, 5);
    parts.push(el('ul', { class: 'others' },
      shown.map((t) => el('li', { text: t, title: t })),
      unit.others.length > shown.length ? el('li', { text: `and ${unit.others.length - shown.length} more` }) : null));
  }
  if (unit.source === 'process') {
    const bits = [`PID ${unit.osProcessId}`, typeName(unit.type)];
    if (unit.cpu != null) bits.push(`${unit.cpu.toFixed(1)}% CPU`);
    parts.push(el('div', { class: 'meta-line', text: bits.join(' · ') }));
  }

  const actions = [];
  const discardable = discardableTabs(unit);
  if (discardable.length && unit.source === 'process') {
    const busy = state.busy.has(unit.key);
    actions.push(el('button', { class: `quiet tint-blue btn-primary${busy ? ' busy' : ''}`, type: 'button', onclick: () => doDiscardUnit(unit.key) },
      busy ? 'Discarding…' : discardable.length === 1 ? 'Discard tab' : `Discard ${discardable.length} tabs`));
  }
  if (unit.canEnd) actions.push(endButton(unit.key));
  if (!unit.essential) {
    actions.push(ignored
      ? el('button', { class: 'quiet', type: 'button', onclick: () => unignore(unit.ignoreKey) }, 'Suggest again')
      : el('button', { class: 'quiet', type: 'button', onclick: () => ignore(unit.key) }, 'Never suggest'));
  }
  if (actions.length) parts.push(el('div', { class: 'detail-actions' }, actions));

  if (unit.type === 'browser') parts.push(el('div', { class: 'note', text: 'Ending this would close Chrome, so Ballast never offers it.' }));
  else if (unit.isSelf) parts.push(el('div', { class: 'note', text: "This is Ballast's own process." }));
  else if (unit.essential && unit.canEnd) parts.push(el('div', { class: 'note', text: 'Chrome needs this one. Ballast never suggests it, and Chrome starts it again if you end it.' }));
  else if (unit.essential) parts.push(el('div', { class: 'note', text: "Part of Chrome's own window, so Ballast never offers to end it." }));
  return parts;
}

function tabLine(tab, ctx) {
  return el('div', { class: `tab-line${tab.discarded ? ' discarded' : ''}` },
    faviconIcon(tab.url),
    el('span', { class: 'tab-text' },
      el('span', { class: 'tab-title', text: tab.title, title: tab.title }),
      el('span', { class: 'tab-sub', text: [tab.host, idleText(tab, ctx.now)].filter(Boolean).join(' · ') })),
    el('span', { class: 'tab-actions' },
      el('button', { class: 'mini', type: 'button', title: 'Go to tab', 'aria-label': `Go to ${tab.title}`, onclick: () => focusTab(tab) }, icon('go')),
      el('button', {
        class: 'mini', type: 'button', title: tab.active ? "Chrome can't discard the tab you're on" : 'Discard: unload it, keep the tab',
        'aria-label': `Discard ${tab.title}`, disabled: tab.active || tab.discarded, onclick: () => doDiscardTab(tab),
      }, icon('moon')),
      el('button', { class: 'mini', type: 'button', title: 'Close tab', 'aria-label': `Close ${tab.title}`, onclick: () => doCloseTab(tab) }, icon('x'))));
}

// MARK: Context menu (Ballast: right-click to restart, copy IDs, never suggest)

function openMenu(event, unit) {
  event.preventDefault();
  const menu = $('menu');
  const items = [];
  const discardable = discardableTabs(unit);
  if (discardable.length) items.push(['Discard', () => doDiscardUnit(unit.key)]);
  if (unit.tabs[0]) items.push([unit.tabs.length > 1 ? 'Go to first tab' : 'Go to tab', () => focusTab(unit.tabs[0])]);
  if (unit.canEnd) items.push(['End process', () => doEnd(unit.key), 'danger']);
  if (items.length) items.push(null);
  if (unit.osProcessId != null) items.push(['Copy process ID', () => navigator.clipboard.writeText(String(unit.osProcessId)).then(() => toast(`Copied ${unit.osProcessId}.`, { kind: 'info' }))]);
  if (!unit.essential) {
    const ignored = state.prefs.ignored.some((n) => n.toLowerCase() === (unit.ignoreKey ?? '').toLowerCase());
    items.push(ignored ? ['Suggest again', () => unignore(unit.ignoreKey)] : ['Never suggest this', () => ignore(unit.key)]);
  }
  menu.replaceChildren(...items.map((item) => item
    ? el('button', { type: 'button', role: 'menuitem', class: item[2] ?? '', onclick: () => { closeMenu(); item[1](); } }, item[0])
    : el('hr')));
  menu.hidden = false;
  const { innerWidth, innerHeight } = window;
  const rect = menu.getBoundingClientRect();
  menu.style.left = `${Math.min(event.clientX, innerWidth - rect.width - 6)}px`;
  menu.style.top = `${Math.min(event.clientY, innerHeight - rect.height - 6)}px`;
  menu.querySelector('button')?.focus();
}

function closeMenu() {
  $('menu').hidden = true;
}

// MARK: Actions

function toggle(key) {
  if (state.expanded.has(key)) state.expanded.delete(key);
  else state.expanded.add(key);
  render();
}

function arm(armKey) {
  clearTimeout(state.armed.get(armKey));
  state.armed.set(armKey, setTimeout(() => {
    state.armed.delete(armKey);
    render();
  }, CONFIRM_MS));
  render();
}

function disarm(armKey) {
  clearTimeout(state.armed.get(armKey));
  state.armed.delete(armKey);
}

function setBusy(key, busy) {
  if (busy) state.busy.add(key);
  else state.busy.delete(key);
  render();
}

function discardMessage(r) {
  if (r.discarded === 0 && r.leftForYou) return [`${r.name} is the tab you're on, so Ballast left it.`, 'info'];
  if (r.discarded === 0) return [`Chrome wouldn't discard ${r.name} right now.`, 'alert'];
  const tabs = plural(r.discarded, 'tab');
  if (r.ended) return [`${r.name} has left the chat. ${tabs} discarded, and Ballast ended the process Chrome kept running.`, 'check'];
  if (!r.stillRunning) return [`${r.name} has left the chat. ${tabs} discarded.`, 'check'];
  if (r.leftForYou) return [`Discarded ${tabs}. ${r.name} stays loaded for the ${plural(r.leftForYou, 'tab')} you're on.`, 'info'];
  if (r.state === 'shared') return [`Discarded ${tabs}. The process still serves frames in other tabs, so Ballast left it.`, 'info'];
  return [`Discarded ${tabs}. Chrome is still using that process for something else, so Ballast left it.`, 'info'];
}

async function doDiscardUnit(key) {
  const unit = currentUnit(key);
  if (!unit || state.busy.has(key)) return;
  setBusy(key, true);
  try {
    const [outcome] = await freeUp([unit], { grace: SINGLE_GRACE_MS });
    await recordWin(winOf([outcome]));
    const [message, kind] = discardMessage(outcome);
    toast(message, { kind });
  } finally {
    setBusy(key, false);
    refreshSoon();
  }
}

async function doDiscardTab(tab) {
  const result = await discardTabs([tab.id]);
  await recordWin({ tabs: result.discarded.length });
  if (result.discarded.length) toast(`Discarded ${tab.title}.`);
  else toast("Chrome won't discard the tab you're on.", { kind: 'info' });
  refreshSoon();
}

async function doCloseTab(tab) {
  await closeTabs([tab.id]);
  toast(`Closed ${tab.title}. ${reopenKeys} brings it back.`);
  refreshSoon();
}

async function doCloseUnit(key) {
  const armKey = `close:${key}`;
  if (!state.armed.has(armKey)) return arm(armKey);
  disarm(armKey);
  const unit = currentUnit(key);
  if (!unit) return;
  const closed = await closeTabs(unit.tabs.map((t) => t.id));
  toast(`Closed ${plural(closed, 'tab')}. ${reopenKeys} brings it back.`);
  refreshSoon();
}

async function doEnd(key) {
  const armKey = `end:${key}`;
  if (!state.armed.has(armKey)) return arm(armKey);
  disarm(armKey);
  const unit = currentUnit(key);
  if (!unit) return;
  setBusy(key, true);
  try {
    const result = await endProcess(unit);
    if (result.ok) await recordWin({ ends: 1, memoryBytes: unit.memoryBytes ?? 0 });
    if (result.ok) toast(`${unit.name} got force quit.`);
    else if (result.reason === 'changed') toast('That process changed since you looked, so nothing was ended.', { kind: 'alert' });
    else if (result.reason === 'gone') toast(`${unit.name} already left.`, { kind: 'info' });
    else toast(`Chrome wouldn't end ${unit.name}: ${result.reason}.`, { kind: 'alert' });
  } finally {
    setBusy(key, false);
    refreshSoon();
  }
}

async function ignore(key) {
  const unit = currentUnit(key);
  if (!unit) return;
  const name = unit.ignoreKey;
  const before = [...state.prefs.ignored];
  state.prefs.ignored = [...new Set([...before, name])].sort((a, b) => a.localeCompare(b));
  await savePrefs(state.prefs);
  render();
  toast(`Ballast won't suggest ${name} again.`, {
    kind: 'info',
    undo: async () => {
      state.prefs.ignored = before;
      await savePrefs(state.prefs);
      render();
    },
  });
}

async function unignore(name) {
  state.prefs.ignored = state.prefs.ignored.filter((n) => n.toLowerCase() !== (name ?? '').toLowerCase());
  await savePrefs(state.prefs);
  render();
  toast(`Ballast can suggest ${name} again.`, { kind: 'info' });
}

async function makeRoom() {
  const advice = state.advice;
  if (!advice) return;
  const shown = state.showAllMoves ? advice.apps : advice.apps.slice(0, MOVES_SHOWN);
  const targets = shown.filter((a) => a.action === 'discard');
  state.confirmingRoom = false;
  if (!targets.length) return render();

  const cta = $('make-room');
  cta.classList.add('busy');
  setText(cta.querySelector('.cta-label'), 'Making room…');
  setText($('make-room-meta'), '');
  render();
  try {
    const before = await measure();
    const units = targets.map((a) => currentUnit(a.unitKey)).filter(Boolean);
    const outcomes = await freeUp(units, { grace: GRACE_MS });
    await recordWin(winOf(outcomes));
    const discarded = outcomes.reduce((n, o) => n + o.discarded, 0);
    await sleep(1000);
    const back = reclaimed(before, await measure());

    const leftover = shown.length - targets.length;
    const tail = leftover ? ` ${plural(leftover, 'suggestion')} need${leftover === 1 ? 's' : ''} you to act on ${leftover === 1 ? 'it' : 'them'}.` : '';
    if (!discarded) toast(`Nothing could be discarded right now.${tail}`, { kind: 'alert' });
    else if (back > 0 && before.kind === 'chrome') toast(`Made room: ${plural(discarded, 'tab')} discarded and ${bytes(back)} came back.${tail}`);
    else if (back > 0) toast(`Made room: ${plural(discarded, 'tab')} discarded, about ${bytes(back)} more free.${tail}`);
    else toast(`Discarded ${plural(discarded, 'tab')}. Chrome hasn't let go of the memory yet.${tail}`, { kind: 'info' });
  } finally {
    cta.classList.remove('busy');
    setText(cta.querySelector('.cta-label'), 'Make room');
    refreshSoon();
    render();
  }
}

// MARK: Panes and settings

function setPane(pane) {
  state.pane = pane;
  $('pane-memory').hidden = pane !== 'memory';
  $('settings').hidden = pane !== 'settings';
  $('pinned').hidden = pane !== 'memory';
  $('tab-memory').setAttribute('aria-selected', String(pane === 'memory'));
  $('open-settings').setAttribute('aria-selected', String(pane === 'settings'));
  if (pane === 'settings') fillSettings();
  $('deck').scrollTop = 0;
  render();
}

let saveTimer = 0;
function savePrefsSoon() {
  clearTimeout(saveTimer);
  saveTimer = setTimeout(() => savePrefs(state.prefs).then(render), 250);
}

const NUMBER_PREFS = [
  ['pref-idle', 'idleMinutes', 5, 1440, 5],
  ['pref-heavy', 'heavyMB', 100, 16000, 50],
  ['pref-growth', 'growthMBPerMinute', 5, 1000, 5],
];

function fillSettings() {
  const p = state.prefs;
  for (const [id, key] of NUMBER_PREFS) $(id).value = p[key];
  $('pref-headsup').setAttribute('aria-checked', String(p.headsUp));
  renderBadgeChoice();
  renderIgnored();
  renderFitted();
  renderExtensions();
  renderWins();
  setText($('settings-note'), state.live
    ? 'This Chrome exposes chrome.processes, so Ballast reads every process directly.'
    : 'chrome.processes only exists on Chrome Dev and Canary, so on this channel Ballast works tab by tab and cannot measure each tab.');
}

/** Freed so far: what Ballast's actions handed back, kept across restarts. */
function renderWins() {
  const w = winsOf(state.local.wins);
  $('wins-section').hidden = noWins(w);
  if (noWins(w)) return;
  const how = [plural(w.tabs, 'tab') + ' put to sleep', w.ends ? `${w.ends} ended` : null].filter(Boolean).join(' and ');
  $('wins').replaceChildren(
    el('div', { class: 'win' }, el('strong', { text: bytes(w.memoryBytes) }), el('span', { text: `of memory from ${how}` })),
    el('div', { class: 'win' }, el('strong', { text: String(w.cacheClears) }), el('span', { text: w.cacheClears === 1 ? 'cache clear' : 'cache clears' })));
  const since = w.since ? new Date(w.since).toLocaleDateString([], { day: 'numeric', month: 'short', year: 'numeric' }) : '';
  setText($('wins-note'), `${since ? `Since ${since}. ` : ''}Memory counts what a process held when it left; a tab that slept while its process kept running adds none.`);
}

let cacheArmed = 0;

/** Asks for the browsingData permission on the first click (Chrome only prompts
 *  inside a click), then needs a second click to clear. */
async function onClearCache(event) {
  const button = event.currentTarget;
  if (!cacheArmed) {
    const granted = await chrome.permissions.request({ permissions: ['browsingData'] }).catch(() => false);
    if (!granted) {
      toast("Ballast needs Chrome's OK to clear its cache.", { kind: 'info' });
      return;
    }
    button.classList.add('armed-blue');
    setText(button, 'Clear it?');
    cacheArmed = setTimeout(() => {
      cacheArmed = 0;
      button.classList.remove('armed-blue');
      setText(button, 'Clear');
    }, CONFIRM_MS);
    return;
  }
  clearTimeout(cacheArmed);
  cacheArmed = 0;
  button.classList.remove('armed-blue');
  setText(button, 'Clearing…');
  button.disabled = true;
  try {
    await clearCache();
    await recordWin({ cacheClears: 1 });
    toast("Cleared Chrome's cache. Sign-ins and history stay.");
  } catch (error) {
    toast(`Chrome wouldn't clear its cache: ${error?.message ?? error}.`, { kind: 'alert' });
  } finally {
    button.disabled = false;
    setText(button, 'Clear');
  }
}

/** The extension audit. Needs the optional "management" permission, asked for on a click. */
async function renderExtensions() {
  const granted = await chrome.permissions.contains({ permissions: ['management'] }).catch(() => false);
  $('extensions-check').hidden = granted;
  const list = $('extensions-list');
  if (!granted) {
    list.hidden = true;
    return;
  }
  const all = await chrome.management.getAll();
  const others = all.filter((e) => e.enabled && e.type === 'extension' && e.id !== chrome.runtime.id);
  const found = everySiteExtensions(all, chrome.runtime.id);
  setText($('extensions-line'), auditLine(found, others.length));
  list.hidden = found.length === 0;
  list.replaceChildren(...found.map(({ name, settingsUrl }) =>
    el('div', { class: 'setting' },
      el('span', { class: 'setting-label', text: name }),
      el('button', { class: 'quiet tint-blue', type: 'button', text: 'Site access', 'aria-label': `Site access for ${name}`, 'data-url': settingsUrl }))));
}

async function renderFitted() {
  const list = $('fitted');
  const note = $('fitted-note');
  const capacity = state.memory?.capacity;
  if (!capacity) {
    list.replaceChildren();
    setText(note, 'Chrome did not report this computer\'s memory, so there is nothing to fit yet.');
    return;
  }
  let values;
  try {
    values = derive(await loadSpec(), capacity);
  } catch {
    list.replaceChildren();
    setText(note, 'The tuning sheet could not be read.');
    return;
  }
  list.replaceChildren(...Object.values(values).map(({ label, why, display }) =>
    el('div', { class: 'setting' },
      el('span', { class: 'setting-label' }, label, el('small', { class: 'caption secondary', text: why })),
      el('span', { class: 'number', text: display }))));
  setText(note, `Balanced for ${bytes(capacity)} of memory. A preview: your settings above stay in charge until tuning is switched on.`);
}

function renderBadgeChoice() {
  for (const button of $('pref-badge').children) {
    const on = button.dataset.value === state.prefs.badge;
    button.setAttribute('aria-checked', String(on));
    button.tabIndex = on ? 0 : -1;
  }
}

function renderIgnored() {
  const box = $('pref-ignored');
  if (!state.prefs.ignored.length) {
    box.replaceChildren(el('span', { class: 'none', text: 'Nothing yet. Right-click any row to stop Ballast suggesting it.' }));
    return;
  }
  box.replaceChildren(...state.prefs.ignored.map((name) => el('span', { class: 'chip' }, name,
    el('button', {
      class: 'mini', type: 'button', 'aria-label': `Suggest ${name} again`,
      onclick: () => {
        state.prefs.ignored = state.prefs.ignored.filter((n) => n !== name);
        renderIgnored();
        savePrefsSoon();
      },
    }, icon('x')))));
}

function setNumberPref(id, key, min, max, raw) {
  const value = Number(raw);
  if (!Number.isFinite(value)) return;
  state.prefs[key] = Math.min(Math.max(Math.round(value), min), max);
  $(id).value = state.prefs[key];
  savePrefsSoon();
}

// MARK: Start

function mountIcons() {
  $('open-page').append(icon('expand'));
  $('dismiss-notice').append(icon('x'));
  for (const node of document.querySelectorAll('[data-icon]')) node.append(icon(node.dataset.icon));
}

async function start() {
  if (isPage) {
    document.body.classList.add('page');
    $('open-page').hidden = true;
  }
  mountIcons();

  const [prefs, session, local] = await Promise.all([
    readPrefs(),
    chrome.storage.session.get(['growth', 'lastActive', 'processes', 'processesAt']),
    chrome.storage.local.get(LOCAL_KEYS),
  ]);
  state.prefs = prefs;
  state.session = session;
  state.local = local;
  loadHeavySheet().then((sheet) => {
    state.heavySheet = sheet;
    schedule();
  }).catch((error) => console.error('Ballast: heavy apps sheet', error));
  // Chrome takes a few seconds to measure every process on demand, so start
  // from the service worker's last sample (at most about 30 s old) and let
  // the first live update replace it. Actions re-check the process first.
  if (state.live && session.processes && Date.now() - (session.processesAt ?? 0) < 90_000) {
    state.processes = session.processes;
    state.stale = true;
    state.updatedAt = session.processesAt;
  }

  if (state.live) {
    chrome.processes.onUpdatedWithMemory.addListener((processes) => {
      state.processes = processes;
      state.stale = false;
      state.updatedAt = Date.now();
      schedule();
    });
    chrome.processes.getProcessInfo([], true).then((processes) => {
      if (!state.processes || state.stale) {
        state.processes = processes;
        state.stale = false;
        state.updatedAt = Date.now();
        schedule();
      }
    }).catch(() => {});
  }

  await Promise.all([loadTabs(), loadMemory()]);
  if (!state.live) state.updatedAt = Date.now();
  render();
  setInterval(() => {
    loadMemory();
    if (!state.live) state.updatedAt = Date.now();
  }, 2000);
  chrome.runtime.sendMessage({ type: 'tick' }).catch(() => {});

  for (const event of [chrome.tabs.onCreated, chrome.tabs.onRemoved, chrome.tabs.onUpdated, chrome.tabs.onActivated, chrome.tabs.onReplaced, chrome.windows.onFocusChanged]) {
    event.addListener(queueTabs);
  }
  chrome.storage.onChanged.addListener((changes, area) => {
    if (area === 'session') {
      for (const [key, change] of Object.entries(changes)) state.session[key] = change.newValue;
      if (changes.lastActive) queueTabs();
      schedule();
    }
    if (area === 'local' && changes.prefs) {
      state.prefs = { ...state.prefs, ...changes.prefs.newValue };
      schedule();
    }
    if (area === 'local' && LOCAL_KEYS.some((key) => key in changes)) {
      for (const key of LOCAL_KEYS) if (key in changes) state.local[key] = changes[key].newValue;
      if (changes.wins && state.pane === 'settings') renderWins();
      schedule();
    }
  });

  const list = $('list');
  list.addEventListener('pointerenter', () => { state.hovering = true; });
  list.addEventListener('pointerleave', () => { state.hovering = false; schedule(); });

  $('filters').addEventListener('click', (event) => {
    const button = event.target.closest('button[data-filter]');
    if (!button) return;
    state.filter = button.dataset.filter;
    render();
  });
  $('search').addEventListener('input', (event) => {
    state.query = event.target.value.trim().toLowerCase();
    render();
  });
  $('make-room').addEventListener('click', () => {
    state.confirmingRoom = !state.confirmingRoom;
    render();
  });
  $('room-cancel').addEventListener('click', () => {
    state.confirmingRoom = false;
    render();
  });
  $('room-go').addEventListener('click', makeRoom);
  $('stats-end').addEventListener('pointerenter', () => glideStats(true));
  $('stats-start').addEventListener('pointerenter', () => glideStats(false));
  $('day-toggle').addEventListener('click', () => {
    state.showDay = !state.showDay;
    renderDay();
  });
  $('spikes-save').addEventListener('click', saveSpikes);
  $('heavy-section').addEventListener('pointerleave', () => settleHeavy(null, CLOSE_AFTER_MS));
  $('open-performance').addEventListener('click', () => chrome.tabs.create({ url: 'chrome://settings/performance' }));
  $('clear-cache').addEventListener('click', onClearCache);
  $('more-moves').addEventListener('click', () => {
    state.showAllMoves = !state.showAllMoves;
    render();
  });
  $('open-page').addEventListener('click', () => {
    chrome.tabs.create({ url: chrome.runtime.getURL('src/popup/popup.html?page=1') });
    window.close();
  });
  $('dismiss-notice').addEventListener('click', () => {
    state.prefs.noticeHidden = true;
    savePrefs(state.prefs);
    render();
  });

  $('extensions-check').addEventListener('click', async () => {
    // Must run inside the click: Chrome only shows the prompt for a user gesture.
    const granted = await chrome.permissions.request({ permissions: ['management'] }).catch(() => false);
    if (granted) renderExtensions();
  });
  $('extensions-list').addEventListener('click', (event) => {
    const url = event.target.closest('[data-url]')?.dataset.url;
    if (url) chrome.tabs.create({ url });
  });
  $('tab-memory').addEventListener('click', () => setPane('memory'));
  $('open-settings').addEventListener('click', () => setPane('settings'));
  for (const [id, key, min, max, step] of NUMBER_PREFS) {
    $(id).addEventListener('change', (event) => setNumberPref(id, key, min, max, event.target.value));
    document.querySelector(`.stepper[data-for="${id}"]`).addEventListener('click', (event) => {
      const button = event.target.closest('button[data-step]');
      if (button) setNumberPref(id, key, min, max, state.prefs[key] + Number(button.dataset.step) * step);
    });
  }
  $('pref-headsup').addEventListener('click', (event) => {
    state.prefs.headsUp = !state.prefs.headsUp;
    event.currentTarget.setAttribute('aria-checked', String(state.prefs.headsUp));
    savePrefsSoon();
  });
  $('pref-badge').addEventListener('click', (event) => {
    const button = event.target.closest('button[data-value]');
    if (!button) return;
    state.prefs.badge = button.dataset.value;
    renderBadgeChoice();
    savePrefsSoon();
  });

  document.addEventListener('click', (event) => {
    if (!$('menu').hidden && !event.target.closest('#menu')) closeMenu();
  });
  $('deck').addEventListener('scroll', closeMenu);
  window.addEventListener('blur', closeMenu);

  // Shortcuts from the Mac app: Cmd/Ctrl+1 and +2 switch panes, Cmd/Ctrl+F filters.
  document.addEventListener('keydown', (event) => {
    const mod = event.metaKey || event.ctrlKey;
    const typing = document.activeElement?.tagName === 'INPUT';
    if (event.key === 'Escape' && !$('menu').hidden) {
      closeMenu();
    } else if (event.key === 'Escape' && state.pane === 'settings') {
      setPane('memory');
    } else if (event.key === 'Escape' && document.activeElement === $('search') && $('search').value) {
      $('search').value = '';
      state.query = '';
      render();
    } else if (mod && event.key === '1') {
      event.preventDefault();
      setPane('memory');
    } else if (mod && event.key === '2') {
      event.preventDefault();
      setPane('settings');
    } else if ((mod && event.key === 'f') || (event.key === '/' && !typing)) {
      event.preventDefault();
      if (state.pane !== 'memory') setPane('memory');
      $('search').focus();
    }
  });
}

start();
