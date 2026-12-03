// Port of Ballast's Advisor ("The move") to Chrome processes and tabs.
//
// Same shape as Advisor.ProcessAdvice in the desktop apps: a base score of
// gigabytes held, multiplied up for idle time, minimised windows and steady
// growth, and down for things that hold live state or wrap up on their own.
// The thresholds are scaled from whole apps down to single Chrome processes.

import { bytes, duration, plural, rate, sentence } from './fmt.js';
import { Pressure } from './pressure.js';
import { discardableTabs } from './model.js';

const GB = 1_073_741_824;
const MB = 1_048_576;

/** Below this a process is not worth a suggestion (Ballast: 512 MB per app). */
export const FLOOR_BYTES = 200 * MB;
/** Under pressure anything this big counts (Ballast: 1 GB per app). */
export const PRESSURE_BYTES = 300 * MB;

export const Severity = Object.freeze({ Info: 0, Warning: 1, Critical: 2 });

/**
 * @param {{
 *   units: any[], pressure: number, memory?: {capacity:number, availableCapacity:number},
 *   chromeBytes?: number|null, growth: import('./growth.js').GrowthTracker,
 *   prefs: typeof import('./model.js').DEFAULT_PREFS, now: number
 * }} input
 */
export function advise(input) {
  const system = systemAdvice(input);
  const hasMemory = input.units.some((u) => u.memoryBytes != null);
  const apps = hasMemory ? processAdvice(input) : tabAdvice(input);
  return { system, apps };
}

function systemAdvice({ pressure, memory, chromeBytes }) {
  if (pressure <= Pressure.Normal || !memory) return [];
  const chrome = chromeBytes != null ? ` Chrome is holding ${bytes(chromeBytes)} of it.` : '';
  return [{
    id: 'pressure',
    kind: 'pressure',
    headline: pressure === Pressure.Critical ? 'Memory is fully cooked' : 'Memory is getting cooked',
    detail: `${bytes(memory.availableCapacity)} left of ${bytes(memory.capacity)}.${chrome}`,
    severity: pressure === Pressure.Critical ? Severity.Critical : Severity.Warning,
    action: 'none',
    reclaimBytes: 0,
    isSystemWide: true,
  }];
}

function isIgnored(prefs, unit) {
  const key = (unit.ignoreKey ?? '').toLowerCase();
  return prefs.ignored.some((name) => name.toLowerCase() === key);
}

/** Milliseconds since the most recently used tab in the unit was in front of
 *  you, and whether that came from Ballast's own tracking or from Chrome's
 *  lastAccessed (which records when a tab was switched to, not left). */
export function idleOf(unit, now) {
  let latest = null;
  let tracked = true;
  for (const tab of unit.tabs) {
    if (tab.discarded) continue;
    const touched = tab.active && !tab.minimized ? now : tab.lastTouched;
    if (touched == null) continue;
    if (latest == null || touched > latest) {
      latest = touched;
      tracked = (tab.active && !tab.minimized) || tab.touchTracked;
    }
  }
  return latest == null ? null : { ms: Math.max(now - latest, 0), tracked };
}

function idleClause(idle) {
  return idle.tracked
    ? `you haven't touched it in ${duration(idle.ms)}`
    : `you last opened it ${duration(idle.ms)} ago`;
}

function liveStateClause(unit) {
  if (unit.tabs.some((t) => t.audible)) return "it's playing audio, so pause it from inside first";
  if (unit.tabs.some((t) => !t.autoDiscardable)) return "it's marked to stay loaded";
  return null;
}

function actionFor(unit) {
  if (discardableTabs(unit).length > 0) return 'discard';
  if (unit.tabs.length > 0) return 'close';
  return unit.canEnd ? 'end' : 'none';
}

function processAdvice({ units, pressure, growth, prefs, now }) {
  const heavyBytes = prefs.heavyMB * MB;
  const growthBps = (prefs.growthMBPerMinute * MB) / 60;
  const idleMs = prefs.idleMinutes * 60_000;
  const candidates = [];

  for (const unit of units) {
    if (unit.essential || isIgnored(prefs, unit)) continue;
    const mem = unit.memoryBytes ?? 0;
    if (mem <= FLOOR_BYTES) continue;

    const growthRate = growth.growthRate(unit.key);
    const isLeak = (growthRate ?? 0) >= growthBps;
    const meetsThreshold = mem >= heavyBytes;
    const pressureRelevant = pressure > Pressure.Normal && mem >= PRESSURE_BYTES;
    const idle = idleOf(unit, now);
    const isIdle = idle != null && idle.ms >= idleMs;
    if (!meetsThreshold && !pressureRelevant && !isLeak && !isIdle) continue;

    // Telling someone to close the tab they are looking at is not advice.
    const frontmost = unit.tabs.some((t) => t.focused);
    if (frontmost && pressure !== Pressure.Critical) continue;

    let score = mem / GB;
    const clauses = [unit.tabs.length > 0
      ? `${bytes(mem)} across ${plural(unit.tabs.length, 'tab')}`
      : `${bytes(mem)} in one ${unit.type === 'extension' ? 'extension' : 'background'} process`];

    if (frontmost) {
      score *= 0.5;
      clauses.push("you're on it rn, so save your work first");
    } else if (isIdle) {
      score *= 1.6;
      clauses.push(idleClause(idle));
    }

    if (unit.tabs.length > 0 && unit.tabs.every((t) => t.minimized)) {
      score *= 1.2;
      clauses.push("it's sitting in a minimized window");
    }

    if (unit.transient) {
      score *= 0.3;
      clauses.push('it usually wraps up on its own');
    }

    if (isLeak) {
      score *= 1.5;
      clauses.push(`it grew ${rate(growthRate)} for the last ${duration(growth.observedSpan(unit.key))}`);
    }

    // Background processes with no tab of their own, like Ballast's
    // system-owned helpers: ending them affects something you can't see.
    if (unit.tabs.length === 0) score *= 0.4;

    if (unit.tabs.some((t) => t.pinned)) {
      score *= 0.7;
      clauses.push('you pinned it');
    }

    const liveState = liveStateClause(unit);
    if (liveState) {
      score *= 0.5;
      clauses.push(liveState);
    }

    const action = actionFor(unit);
    const idleOnly = !meetsThreshold && !pressureRelevant && !isLeak;
    const tail = action === 'discard'
      ? (isLeak ? '. Discard it and you get that memory back. It reloads when you click it.' : '.')
      : action === 'end' ? '. Ending it stops it until Chrome starts it again.' : '.';

    candidates.push({
      id: `move:${unit.key}`,
      kind: isLeak ? 'leak' : idleOnly ? 'idle' : 'heavy',
      unitKey: unit.key,
      name: unit.name,
      headline: isLeak
        ? `${unit.name} keeps growing, kinda sus`
        : idleOnly ? `${unit.name} is sitting idle` : `${unit.name} is hogging RAM`,
      detail: sentence(clauses) + tail,
      severity: isLeak || pressure > Pressure.Normal ? Severity.Warning : Severity.Info,
      action,
      reclaimBytes: mem,
      partial: action === 'discard' && discardableTabs(unit).length < unit.tabs.length,
      isLeak,
      holdsLiveState: !!liveState,
      score,
    });
  }

  return candidates.sort((a, b) => b.score - a.score);
}

/** Without per-process memory the only honest signal is how long a tab has
 *  been left alone, so the score is idle hours with the same multipliers. */
function tabAdvice({ units, pressure, prefs, now }) {
  const idleMs = prefs.idleMinutes * 60_000;
  const candidates = [];

  for (const unit of units) {
    if (isIgnored(prefs, unit)) continue;
    const tab = unit.tabs[0];
    if (!tab || tab.discarded || tab.active) continue;
    const idle = idleOf(unit, now);
    if (idle == null || idle.ms < idleMs) continue;

    let score = idle.ms / 3_600_000;
    const clauses = [idleClause(idle)];
    if (tab.minimized) {
      score *= 1.2;
      clauses.push("it's sitting in a minimized window");
    }
    if (tab.pinned) {
      score *= 0.7;
      clauses.push('you pinned it');
    }
    const liveState = liveStateClause(unit);
    if (liveState) {
      score *= 0.5;
      clauses.push(liveState);
    }

    const text = sentence(clauses);
    candidates.push({
      id: `move:${unit.key}`,
      kind: 'idle',
      unitKey: unit.key,
      name: unit.name,
      headline: `${unit.name} is sitting idle`,
      detail: `${text.charAt(0).toUpperCase()}${text.slice(1)}. Discard it and it reloads when you click it.`,
      severity: pressure > Pressure.Normal ? Severity.Warning : Severity.Info,
      action: 'discard',
      reclaimBytes: 0,
      partial: false,
      isLeak: false,
      holdsLiveState: !!liveState,
      score,
    });
  }

  return candidates.sort((a, b) => b.score - a.score);
}
