// The Ballast panel. Samples live while open: chrome.processes pushes a fresh
// snapshot about once a second, tabs are re-read on tab events, and system
// memory is polled every two seconds. Growth and idle history come from the
// service worker, which keeps sampling when the panel is closed.

import { advise } from '../core/advisor.js';
import { bytes, duration, plural, rate } from '../core/fmt.js';
import { GrowthTracker } from '../core/growth.js';
import { categoryOf, discardableTabs, typeName } from '../core/model.js';
import { Pressure, pressureClass, pressureLabel } from '../core/pressure.js';
import {
  GRACE_MS, buildSnapshot, closeTabs, discardTabs, endProcess, faviconUrl, focusTab, freeUp,
  hasProcessesApi, measure, readMemory, readPrefs, readTabs, reclaimed, savePrefs,
} from '../chrome.js';
import { icon, typeIcon } from './icons.js';

const $ = (id) => document.getElementById(id);
const WINDOW_MS = 30 * 60_000;
const BARS = 30;
const SEGMENTS = 24;
const MOVES_SHOWN = 3;
const CONFIRM_MS = 4000;
const SINGLE_GRACE_MS = 2500;
const MB = 1_048_576;
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const isMac = /Mac/i.test(navigator.userAgentData?.platform ?? navigator.platform);
const isPage = new URLSearchParams(location.search).has('page');
const reopenKeys = isMac ? '⌘⇧T' : 'Ctrl+Shift+T';

const state = {
  live: hasProcessesApi(),
  processes: null,
  stale: false,
  tabs: [],
  memory: null,
  prefs: null,
  session: {},
  filter: 'all',
  query: '',
  sort: 'memory',
  expanded: new Set(),
  armed: new Map(),
  busy: new Set(),
  showAllMoves: false,
  hovering: false,
  order: [],
  snapshot: null,
  advice: null,
  units: new Map(),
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

function favicon(url, fallback = 'globe') {
  const src = faviconUrl(url);
  if (!src) return icon(fallback);
  const img = el('img', { src, alt: '', loading: 'lazy' });
  img.addEventListener('error', () => img.replaceWith(icon(fallback)), { once: true });
  return img;
}

function unitIcon(unit) {
  if (unit.type === 'browser' || unit.isSelf) return el('img', { src: '../../icons/icon32.png', alt: '' });
  if (unit.tabs[0]) return favicon(unit.tabs[0].url);
  return icon(typeIcon(unit.type));
}

function iconSig(unit) {
  if (unit.type === 'browser' || unit.isSelf) return 'logo';
  return unit.tabs[0]?.url ? `f:${unit.tabs[0].url}` : `t:${unit.type}`;
}

/** "1.8 GB" as a thin figure with a small caps unit. */
function figure(node, text) {
  const [number, unit] = text.split(' ');
  const sig = `${number}|${unit ?? ''}`;
  if (node.dataset.sig === sig) return;
  node.dataset.sig = sig;
  node.replaceChildren(number, unit ? el('span', { class: 'unit', text: unit }) : '');
}

/** Compact sizes for tight columns: 682M, 5.8G. */
function short(value) {
  if (value == null) return '—';
  const gb = value / 1_073_741_824;
  if (gb >= 10) return `${gb.toFixed(0)}G`;
  if (gb >= 1) return `${gb.toFixed(1)}G`;
  return `${Math.round(value / MB)}M`;
}

// MARK: Toast

let toastTimer = 0;
function toast(message, { kind = 'check', undo } = {}) {
  const node = $('toast');
  node.replaceChildren(el('i', { class: `led ${kind === 'alert' ? 'alert' : kind === 'info' ? 'info' : ''}` }), el('span', { text: message }));
  node.style.pointerEvents = undo ? 'auto' : 'none';
  if (undo) {
    node.append(el('button', {
      class: 'cmd', type: 'button',
      onclick: () => { undo(); node.classList.remove('show'); },
    }, 'Undo'));
  }
  node.classList.add('show');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => node.classList.remove('show'), undo ? 6000 : 4200);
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
  state.memory = await readMemory();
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

  renderBar(snapshot, waiting);
  renderReadout(snapshot, waiting);
  $('mode-notice').hidden = waiting || snapshot.mode !== 'tabs' || !!state.prefs.noticeHidden;
  renderMoves(advice, waiting);
  renderList(snapshot, growth, waiting);
}

function renderBar(s, waiting) {
  $('pressure-pill').className = `state ${pressureClass(s.pressure)}`;
  setText($('pressure-label'), pressureLabel(s.pressure));

  const status = waiting ? 'Connecting'
    : state.stale ? 'Last sample · going live'
      : s.mode === 'processes' ? `Live · ${plural(s.units.length, 'process', 'processes')}`
        : `Live · ${plural(s.tabs.length, 'tab')} · tabs only`;
  setText($('foot-text'), status);
  setText($('foot-right'), s.discardedCount ? `${s.discardedCount} discarded` : '');
  $('foot').classList.toggle('stale', waiting || state.stale);
}

function renderReadout(s, waiting) {
  const m = s.memory;
  const total = m?.capacity ?? 0;
  const available = m?.availableCapacity ?? 0;
  const used = Math.max(total - available, 0);
  const usedFrac = total ? used / total : 0;
  const openTabs = s.tabs.filter((t) => !t.discarded).length;
  const pc = pressureClass(s.pressure);

  if (s.chromeBytes != null) {
    setText($('main-label'), 'Chrome');
    figure($('hero-value'), bytes(s.chromeBytes));
    setText($('hero-caption'), `${plural(s.units.length, 'process', 'processes')} · ${plural(openTabs, 'tab')}`);
  } else {
    setText($('main-label'), 'In use');
    figure($('hero-value'), total ? bytes(used) : '—');
    setText($('hero-caption'), waiting ? 'Reading Chrome processes' : `${plural(openTabs, 'tab')} open`);
  }

  // System: a number and a segmented meter, one segment per 1/24 of RAM.
  $('system-gauge').className = `gauge system ${pc}`;
  figure($('ring-value'), total ? `${Math.round(usedFrac * 100)} %` : '—');
  setText($('system-caption'), total ? `${bytes(used)} of ${bytes(total)}` : '');
  const chromeSegs = s.chromeBytes != null && total ? Math.max(1, Math.round((s.chromeBytes / total) * SEGMENTS)) : 0;
  const usedSegs = Math.min(SEGMENTS, Math.max(chromeSegs, Math.round(usedFrac * SEGMENTS)));
  const meterSig = `${chromeSegs}|${usedSegs}`;
  const meter = $('meter');
  if (meter.dataset.sig !== meterSig) {
    meter.dataset.sig = meterSig;
    let cells = '';
    for (let i = 0; i < SEGMENTS; i++) cells += `<i class="${i < chromeSegs ? 'chrome' : i < usedSegs ? 'other' : ''}"></i>`;
    meter.innerHTML = cells;
  }
  // Swatches match the meter segments, so the legend needs values, not words.
  const legend = s.chromeBytes != null
    ? [['var(--blue)', 'Chrome', short(s.chromeBytes)], ['var(--warm)', 'Other apps', short(Math.max(used - s.chromeBytes, 0))], ['var(--unlit)', 'Free', short(available)]]
    : [['var(--warm)', 'In use', short(used)], ['var(--unlit)', 'Free', short(available)]];
  patch($('legend'), legend.map((l) => l.join(':')).join('|'), () => legend.map(([color, label, value]) =>
    el('span', { title: label }, el('i', { class: 'sw', style: `background:${color}` }), el('b', { text: value }))));

  renderHistogram(s);
}

/** Thirty bars over the last 30 minutes (or what history exists), one bar per
 *  slice, tinted where memory pressure was raised. Empty slices stay unlit. */
function renderHistogram(s) {
  const now = Date.now();
  const points = (state.session.history ?? []).filter((p) => p.t >= now - WINDOW_MS && p.total);
  if (s.memory?.capacity) {
    points.push({ t: now, total: s.memory.capacity, available: s.memory.availableCapacity, chrome: s.chromeBytes, pressure: s.pressure });
  }
  const useChrome = s.chromeBytes != null;
  const series = points
    .filter((p) => !useChrome || p.chrome != null)
    .map((p) => ({ t: p.t, v: useChrome ? p.chrome : p.total - p.available, pressure: p.pressure }));

  const span = Math.min(Math.max(now - (series[0]?.t ?? now), 60_000), WINDOW_MS);
  const start = now - span;
  setText($('graph-start'), `${duration(span)} ago`);

  const buckets = Array.from({ length: BARS }, () => null);
  for (const p of series) {
    const i = Math.min(BARS - 1, Math.max(0, Math.floor(((p.t - start) / span) * BARS)));
    const b = buckets[i];
    buckets[i] = b ? { v: Math.max(b.v, p.v), pressure: Math.max(b.pressure, p.pressure) } : { v: p.v, pressure: p.pressure };
  }
  const values = buckets.filter(Boolean).map((b) => b.v);
  const max = Math.max(...values, 1);
  const min = Math.min(...values, max);
  const pad = Math.max((max - min) * 0.25, max * 0.08);
  const lo = Math.max(min - pad, 0);
  const hi = max + pad * 0.4;

  let bars = '';
  buckets.forEach((b, i) => {
    if (!b) {
      bars += '<i class="off"></i>';
      return;
    }
    const h = Math.max(3, Math.round(((b.v - lo) / (hi - lo)) * 38));
    const cls = i === BARS - 1 ? 'now' : b.pressure === Pressure.Critical ? 'crit' : b.pressure > Pressure.Normal ? 'warn' : '';
    bars += `<i class="${cls}" style="height:${h}px"></i>`;
  });
  const graph = $('graph');
  graph.classList.toggle('sys', !useChrome);
  graph.innerHTML = bars;
}

// MARK: Suggestions

function renderMoves(advice, waiting) {
  const shown = state.showAllMoves ? advice.apps : advice.apps.slice(0, MOVES_SHOWN);
  const items = [
    ...advice.system.map((a) => ({ kind: 'system', a })),
    ...shown.map((a) => ({ kind: 'app', a })),
  ];
  if (!items.length) items.push({ kind: waiting ? 'waiting' : 'calm', a: { id: waiting ? 'waiting' : 'calm' } });
  setText($('moves-count'), waiting || !advice.apps.length ? '' : String(advice.apps.length).padStart(2, '0'));

  reconcile($('moves'), items, (item) => item.a.id, createMove, updateMove);

  const more = $('more-moves');
  more.hidden = advice.apps.length <= MOVES_SHOWN;
  setText(more, state.showAllMoves ? 'Show fewer' : `+${advice.apps.length - MOVES_SHOWN} more`);

  const targets = shown.filter((a) => a.action === 'discard');
  const cta = $('make-room');
  if (!cta.classList.contains('busy')) {
    cta.hidden = !targets.length;
    cta.disabled = !targets.length;
    const reclaim = targets.reduce((sum, a) => sum + (a.reclaimBytes ?? 0), 0);
    setText($('make-room-meta'), reclaim ? short(reclaim) : String(targets.length));
  }
}

function createMove(item) {
  if (item.kind === 'calm' || item.kind === 'waiting') return el('div', { class: 'calm' });
  return el('article', { class: 'move' },
    el('span', { class: 'glyph' }),
    el('h3'),
    el('span', { class: 'size' }),
    el('p'),
    el('div', { class: 'move-actions' }));
}

function updateMove(node, item) {
  if (item.kind === 'calm' || item.kind === 'waiting') {
    const p = state.prefs;
    const mode = state.snapshot.mode;
    node.classList.toggle('waiting', item.kind === 'waiting');
    patch(node, `${item.kind}|${p.idleMinutes}|${p.heavyMB}|${mode}`, () => [
      el('i', { class: 'led' }),
      el('div', {},
        item.kind === 'waiting' ? 'Sizing up Chrome' : 'Nothing to cut. Chrome is behaving.',
        item.kind === 'waiting' ? null : el('small', {
          text: mode === 'processes'
            ? `Flags tabs idle ${p.idleMinutes} min, anything over ${bytes(p.heavyMB * MB)}, anything that keeps growing.`
            : `Flags tabs left alone for ${p.idleMinutes} min.`,
        })),
    ]);
    return;
  }

  const a = item.a;
  node.className = `move sev-${a.severity} kind-${a.kind ?? 'heavy'}`;
  const [glyph, title, size, detail, actions] = node.children;
  glyph.className = `glyph ${a.kind ?? 'heavy'}`;
  setText(title, a.headline);
  setText(size, a.reclaimBytes ? `${a.partial ? '≤' : ''}${bytes(a.reclaimBytes)}` : '');
  setText(detail, a.detail);

  const key = a.unitKey;
  patch(actions, `${a.action}|${state.armed.has(`end:${key}`)}|${state.armed.has(`close:${key}`)}|${state.busy.has(key)}`, () => moveButtons(a));
}

function moveButtons(a) {
  if (a.action === 'none' || !a.unitKey) return [];
  const key = a.unitKey;
  const busy = state.busy.has(key);
  const buttons = [];
  if (a.action === 'discard') {
    buttons.push(el('button', { class: `cmd btn-primary${busy ? ' busy' : ''}`, type: 'button', onclick: () => doDiscardUnit(key) },
      busy ? 'Discarding' : 'Discard'));
  } else if (a.action === 'end') {
    buttons.push(endButton(key));
  } else if (a.action === 'close') {
    const armed = state.armed.has(`close:${key}`);
    buttons.push(el('button', { class: `cmd danger btn-danger${armed ? ' armed' : ''}`, type: 'button', onclick: () => doCloseUnit(key) },
      armed ? 'Close it?' : 'Close tab'));
  }
  buttons.push(el('button', { class: 'cmd ghost btn-quiet', type: 'button', onclick: () => ignore(key) }, 'Never suggest'));
  return buttons;
}

function endButton(key) {
  const unit = currentUnit(key);
  const armed = state.armed.has(`end:${key}`);
  const busy = state.busy.has(key);
  const label = armed ? (unit?.essential ? 'End? Chrome restarts it' : 'End it?') : 'End process';
  return el('button', { class: `cmd danger btn-danger${armed ? ' armed' : ''}${busy ? ' busy' : ''}`, type: 'button', onclick: () => doEnd(key) },
    busy ? 'Ending' : label);
}

// MARK: Process table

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
  const by = state.sort === 'cpu' ? (u) => u.cpu ?? -1 : (u) => u.memoryBytes ?? -1;
  return units.sort((a, b) => by(b) - by(a));
}

function renderList(s, growth, waiting) {
  const list = $('list');
  const tabsMode = s.mode === 'tabs';
  setText($('list-title'), tabsMode ? 'Tabs' : 'Processes');
  setText($('list-count'), waiting ? '' : String(s.units.length).padStart(2, '0'));
  $('filters').hidden = tabsMode;
  setText($('sort-mem'), tabsMode ? 'Idle' : 'Mem');
  $('sort-cpu').hidden = tabsMode;
  $('sort-mem').classList.toggle('active', tabsMode || state.sort === 'memory');
  $('sort-cpu').classList.toggle('active', !tabsMode && state.sort === 'cpu');

  if (waiting) {
    if (!list.querySelector('.skeleton')) list.replaceChildren(...Array.from({ length: 8 }, () => el('div', { class: 'skeleton' })));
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
  const main = el('button', { class: 'row-main', type: 'button', 'aria-expanded': 'false', onclick: () => toggle(row.dataset.key) },
    el('span', { class: 'row-icon' }),
    el('span', { class: 'row-text' }, el('span', { class: 'row-title' }), el('span', { class: 'row-meta' })),
    el('span', { class: 'row-mem' }),
    el('span', { class: 'row-cpu' }));
  row.append(el('div', { class: 'row-line' }, main, el('span', { class: 'quick' })), el('span', { class: 'row-bar' }));
  return row;
}

function idleText(tab, now) {
  if (tab.discarded) return 'Discarded';
  if (tab.active && !tab.minimized) return tab.focused ? 'Here' : 'Showing';
  if (tab.lastTouched == null) return '';
  return duration(now - tab.lastTouched);
}

function updateRow(row, unit, ctx) {
  const open = state.expanded.has(unit.key);
  row.classList.toggle('open', open);
  // Look the bar up by class: an expanded row has its detail between the two.
  const line = row.firstElementChild;
  const bar = row.querySelector(':scope > .row-bar');
  const [main, quick] = line.children;
  main.setAttribute('aria-expanded', String(open));
  const [ico, text, mem, cpu] = main.children;
  const [title, meta] = text.children;

  patch(ico, iconSig(unit), () => unitIcon(unit));

  const growthRate = ctx.growth.growthRate(unit.key);
  const leaking = growthRate != null && growthRate >= ctx.growthBps;
  const tab = unit.tabs[0];
  const titleText = unit.tabs.length ? tab.title : unit.name;
  setText(title, titleText);
  title.title = titleText;

  let metaText;
  if (ctx.mode === 'tabs') metaText = tab.host || '';
  else if (unit.tabs.length) metaText = unit.tabs.length > 1 ? `${unit.name} ×${unit.tabs.length}` : unit.name;
  else metaText = unit.label || typeName(unit.type);

  const focused = unit.tabs.some((t) => t.focused);
  const audible = unit.tabs.some((t) => t.audible);
  const pinned = unit.tabs.some((t) => t.pinned);
  patch(meta, `${metaText}|${leaking ? Math.round(growthRate / 1024) : ''}|${pinned}|${audible}|${unit.isSelf}|${focused}`, () => [
    leaking ? el('span', { class: 'flag leak', text: `+${rate(growthRate).replace(' ', '')}` }) : null,
    focused ? el('span', { class: 'flag here', text: 'Here' }) : null,
    unit.isSelf ? el('span', { class: 'flag self', text: 'Ballast' }) : null,
    audible ? icon('audio') : null,
    pinned ? icon('pin') : null,
    el('span', { class: 't', text: metaText }),
  ]);

  if (ctx.mode === 'tabs') {
    mem.className = 'row-mem dim';
    setText(mem, idleText(tab, ctx.now));
    setText(cpu, '');
    bar.style.width = '0';
  } else {
    mem.className = `row-mem${leaking ? ' leak' : ''}`;
    setText(mem, bytes(unit.memoryBytes));
    cpu.className = `row-cpu${(unit.cpu ?? 0) >= 5 ? ' hot' : ''}`;
    setText(cpu, unit.cpu == null ? '—' : unit.cpu.toFixed(1));
    bar.className = `row-bar${leaking ? ' leak' : ''}`;
    bar.style.width = `${((unit.memoryBytes ?? 0) / ctx.maxMem) * 100}%`;
  }

  updateQuick(quick, unit);

  let detail = row.querySelector('.row-detail');
  if (!open) {
    detail?.remove();
    return;
  }
  if (!detail) {
    detail = el('div', { class: 'row-detail' });
    line.after(detail);
  }
  patch(detail, JSON.stringify([
    unit.tabs.map((t) => [t.id, t.title, t.discarded, t.active, t.focused, t.pinned, t.audible, idleText(t, ctx.now)]),
    unit.others, unit.osProcessId, unit.cpu?.toFixed(0),
    state.armed.has(`end:${unit.key}`), state.busy.has(unit.key),
  ]), () => detailContent(unit, ctx));
}

function updateQuick(quick, unit) {
  const discardable = discardableTabs(unit).length > 0;
  const armed = state.armed.has(`end:${unit.key}`);
  const canEnd = unit.canEnd && !unit.essential;
  patch(quick, `${discardable}|${canEnd}|${armed}|${unit.source}`, () => {
    const out = [];
    if (discardable) {
      out.push(el('button', {
        class: 'key', type: 'button', title: 'Discard: unload it, keep the tab', 'aria-label': `Discard ${unit.name}`,
        onclick: () => doDiscardUnit(unit.key),
      }, icon('moon')));
    }
    if (unit.source === 'tab' && unit.tabs[0]) {
      out.push(el('button', {
        class: 'key', type: 'button', title: 'Go to tab', 'aria-label': `Go to ${unit.tabs[0].title}`,
        onclick: () => focusTab(unit.tabs[0]),
      }, icon('go')));
    }
    if (canEnd) {
      out.push(el('button', {
        class: `key danger${armed ? ' armed' : ''}`, type: 'button', title: armed ? 'Click again to end it' : 'End process',
        'aria-label': `End ${unit.name}`, onclick: () => doEnd(unit.key),
      }, icon('power')));
    }
    return out;
  });
}

function detailContent(unit, ctx) {
  const parts = [];
  if (unit.tabs.length) parts.push(el('div', { class: 'tabs-in' }, unit.tabs.map((tab) => tabLine(tab, ctx))));
  if (unit.others.length) {
    const shown = unit.others.slice(0, 6);
    parts.push(el('div', {},
      el('div', { class: 'label others-title', text: unit.tabs.length ? 'Also running here' : 'Running here' }),
      el('ul', { class: 'others' }, shown.map((t) => el('li', { text: t, title: t })),
        unit.others.length > shown.length ? el('li', { text: `+${unit.others.length - shown.length} more` }) : null)));
  }

  if (unit.source === 'process') {
    parts.push(el('div', { class: 'meta-line' },
      'PID ', el('b', { text: String(unit.osProcessId) }), ' · ', typeName(unit.type),
      unit.cpu != null ? [' · CPU ', el('b', { text: `${unit.cpu.toFixed(1)}%` })] : null,
      unit.memoryBytes != null ? [' · Mem ', el('b', { text: bytes(unit.memoryBytes) })] : null));
  }

  const actions = [];
  const discardable = discardableTabs(unit);
  if (discardable.length && unit.source === 'process') {
    const busy = state.busy.has(unit.key);
    actions.push(el('button', { class: `cmd btn-primary${busy ? ' busy' : ''}`, type: 'button', onclick: () => doDiscardUnit(unit.key) },
      busy ? 'Discarding' : discardable.length === 1 ? 'Discard tab' : `Discard ${discardable.length} tabs`));
  }
  if (unit.canEnd) actions.push(endButton(unit.key));
  if (!unit.essential) {
    actions.push(el('button', { class: 'cmd ghost push', type: 'button', onclick: () => ignore(unit.key) }, 'Never suggest'));
  }
  if (actions.length) parts.push(el('div', { class: 'detail-actions' }, actions));

  if (unit.type === 'browser') parts.push(el('div', { class: 'note', text: 'Ending this would close Chrome, so Ballast never offers it.' }));
  else if (unit.isSelf) parts.push(el('div', { class: 'note', text: "This is Ballast's own process." }));
  else if (unit.essential && unit.canEnd) parts.push(el('div', { class: 'note', text: 'Chrome needs this one. Never suggested, and Chrome restarts it if you end it.' }));
  else if (unit.essential) parts.push(el('div', { class: 'note', text: "Part of Chrome's own window, so Ballast never offers to end it." }));
  return parts;
}

function tabLine(tab, ctx) {
  const idle = idleText(tab, ctx.now);
  return el('div', { class: `tab-row${tab.discarded ? ' discarded' : ''}` },
    el('span', { class: 'ico' }, favicon(tab.url)),
    el('span', { class: 'tab-text' },
      el('span', { class: 'tab-title', text: tab.title, title: tab.title }),
      el('span', { class: 'tab-sub', text: [tab.host, idle].filter(Boolean).join(' · ') })),
    el('span', { class: 'tab-actions' },
      el('button', { class: 'key', type: 'button', title: 'Go to tab', 'aria-label': `Go to ${tab.title}`, onclick: () => focusTab(tab) }, icon('go')),
      el('button', {
        class: 'key', type: 'button', title: tab.active ? "Chrome can't discard the tab you're on" : 'Discard: unload it, keep the tab',
        'aria-label': `Discard ${tab.title}`, disabled: tab.active || tab.discarded, onclick: () => doDiscardTab(tab),
      }, icon('moon')),
      el('button', { class: 'key', type: 'button', title: 'Close tab', 'aria-label': `Close ${tab.title}`, onclick: () => doCloseTab(tab) }, icon('x'))));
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
    const [message, kind] = discardMessage(outcome);
    toast(message, { kind });
  } finally {
    setBusy(key, false);
    refreshSoon();
  }
}

async function doDiscardTab(tab) {
  const result = await discardTabs([tab.id]);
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

async function makeRoom() {
  const advice = state.advice;
  if (!advice) return;
  const shown = state.showAllMoves ? advice.apps : advice.apps.slice(0, MOVES_SHOWN);
  const targets = shown.filter((a) => a.action === 'discard');
  if (!targets.length) return;

  const cta = $('make-room');
  cta.classList.add('busy');
  cta.disabled = true;
  setText(cta.querySelector('.cta-label'), 'Making room');
  setText($('make-room-meta'), '');
  try {
    const before = await measure();
    const units = targets.map((a) => currentUnit(a.unitKey)).filter(Boolean);
    const outcomes = await freeUp(units, { grace: GRACE_MS });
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

// MARK: Settings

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

function openSettings() {
  const p = state.prefs;
  for (const [id, key] of NUMBER_PREFS) $(id).value = p[key];
  $('pref-headsup').setAttribute('aria-checked', String(p.headsUp));
  renderBadgeChoice();
  renderIgnored();
  setText($('settings-note'), state.live
    ? 'This Chrome exposes chrome.processes, so Ballast reads every process directly.'
    : 'chrome.processes only exists on Chrome Dev and Canary, so on this channel Ballast works tab by tab and cannot measure each tab.');
  $('settings').hidden = false;
  $('close-settings').focus();
}

function closeSettings() {
  $('settings').hidden = true;
  $('open-settings').focus();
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
    box.replaceChildren(el('span', { class: 'none', text: 'Nothing yet. Use Never suggest on any row.' }));
    return;
  }
  box.replaceChildren(...state.prefs.ignored.map((name) => el('span', { class: 'chip' }, name,
    el('button', {
      type: 'button', 'aria-label': `Suggest ${name} again`,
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
  $('open-settings').append(icon('settings'));
  $('close-settings').append(icon('x'));
  $('dismiss-notice').append(icon('x'));
  for (const node of document.querySelectorAll('[data-icon]')) node.append(icon(node.dataset.icon));
}

async function start() {
  if (isPage) {
    document.body.classList.add('page');
    $('open-page').hidden = true;
  }
  mountIcons();

  const [prefs, session] = await Promise.all([
    readPrefs(),
    chrome.storage.session.get(['growth', 'lastActive', 'history', 'processes', 'processesAt']),
  ]);
  state.prefs = prefs;
  state.session = session;
  // Chrome takes a few seconds to measure every process on demand, so start
  // from the service worker's last sample (at most about 30 s old) and let
  // the first live update replace it. Actions re-check the process first.
  if (state.live && session.processes && Date.now() - (session.processesAt ?? 0) < 90_000) {
    state.processes = session.processes;
    state.stale = true;
  }

  if (state.live) {
    chrome.processes.onUpdatedWithMemory.addListener((processes) => {
      state.processes = processes;
      state.stale = false;
      schedule();
    });
    chrome.processes.getProcessInfo([], true).then((processes) => {
      if (!state.processes || state.stale) {
        state.processes = processes;
        state.stale = false;
        schedule();
      }
    }).catch(() => {});
  }

  await Promise.all([loadTabs(), loadMemory()]);
  render();
  setInterval(loadMemory, 2000);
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
  for (const id of ['sort-mem', 'sort-cpu']) {
    $(id).addEventListener('click', (event) => {
      state.sort = event.currentTarget.dataset.sort;
      render();
    });
  }
  $('make-room').addEventListener('click', makeRoom);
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

  $('open-settings').addEventListener('click', openSettings);
  $('close-settings').addEventListener('click', closeSettings);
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

  document.addEventListener('keydown', (event) => {
    const typing = document.activeElement?.tagName === 'INPUT';
    if (event.key === 'Escape' && !$('settings').hidden) {
      closeSettings();
    } else if (event.key === 'Escape' && document.activeElement === $('search') && $('search').value) {
      $('search').value = '';
      state.query = '';
      render();
    } else if ((event.key === '/' && !typing) || ((event.metaKey || event.ctrlKey) && event.key === 'f')) {
      event.preventDefault();
      $('list-section').scrollIntoView({ block: 'start' });
      $('search').focus();
    }
  });
}

start();
