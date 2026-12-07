// The pressure log behind "Last 24 hours": a port of PressureJournal from the
// Mac app (macos/Sources/Ballast/Model/Timeline.swift). An episode opens when
// memory pressure leaves normal and closes when it returns; a flap within the
// merge gap joins the episode before it. Each episode keeps the heaviest units
// from its worst moment. Plain data in and out, so it survives the service
// worker sleeping between samples.

import { Pressure } from './pressure.js';

export const MERGE_GAP_MS = 120_000;
export const KEEP = 120;
const DAY_MS = 86_400_000;

/**
 * @typedef {{name: string, bytes: number}} Culprit
 * @typedef {{start: number, end: number|null, peak: number, peakUsed: number, culprits: Culprit[], lastSeen: number}} Episode
 */

export class PressureJournal {
  /** @param {Episode[]} episodes */
  constructor(episodes = [], { mergeGap = MERGE_GAP_MS, keep = KEEP } = {}) {
    this.episodes = [...episodes].sort((a, b) => a.start - b.start);
    this.mergeGap = mergeGap;
    this.keep = keep;
  }

  static fromJSON(data) {
    return new PressureJournal(Array.isArray(data) ? data : []);
  }

  toJSON() {
    return this.episodes;
  }

  get open() {
    const last = this.episodes.at(-1);
    return last && last.end == null ? last : null;
  }

  /**
   * Records one sample. Returns true when the log changed in a way worth saving
   * at once: an episode opened, closed, or got worse.
   * @param {number} pressure a Pressure value
   * @param {number} usedFraction share of memory in use, 0 to 1
   * @param {Culprit[]} culprits heaviest first
   */
  observe(pressure, usedFraction, culprits, now) {
    const last = this.episodes.at(-1);
    if (pressure === Pressure.Normal) {
      if (!last || last.end != null) return false;
      last.end = now;
      return true;
    }
    if (last && (last.end == null || now - last.end <= this.mergeGap)) {
      last.end = null;
      last.lastSeen = now;
      const worse = pressure > last.peak || (pressure === last.peak && usedFraction > last.peakUsed);
      if (worse) {
        last.peak = Math.max(last.peak, pressure);
        last.peakUsed = usedFraction;
        if (culprits.length) last.culprits = culprits;
      }
      return worse;
    }
    this.episodes.push({ start: now, end: null, peak: pressure, peakUsed: usedFraction, culprits, lastSeen: now });
    if (this.episodes.length > this.keep) this.episodes.splice(0, this.episodes.length - this.keep);
    return true;
  }

  /** After Chrome restarts, an episode still open ends where it was last seen. */
  closeDangling() {
    const last = this.episodes.at(-1);
    if (!last || last.end != null) return false;
    last.end = last.lastSeen ?? last.start;
    return true;
  }

  /** Episodes that touched the last day, oldest first. */
  recent(now, span = DAY_MS) {
    return this.episodes.filter((e) => (e.end ?? now) >= now - span);
  }

  /** The day in one line's worth of numbers, or null when the day was calm. */
  summary(since, now) {
    const recent = this.episodes.filter((e) => (e.end ?? now) >= since);
    if (!recent.length) return null;
    const tally = new Map();
    for (const episode of recent) {
      const top = episode.culprits[0];
      if (top) tally.set(top.name, (tally.get(top.name) ?? 0) + 1);
    }
    // Most often top of the list; ties go to the name first in the alphabet.
    let suspect = null;
    for (const [name, count] of tally) {
      if (!suspect || count > suspect.count || (count === suspect.count && name < suspect.name)) suspect = { name, count };
    }
    return {
      count: recent.length,
      critical: recent.filter(isCritical).length,
      totalMs: recent.reduce((sum, e) => sum + duration(e, now), 0),
      usualSuspect: suspect && (suspect.count >= 2 || recent.length === 1) ? suspect.name : null,
      suspectCount: suspect?.count ?? 0,
    };
  }
}

export const isCritical = (episode) => episode.peak >= Pressure.Critical;

export const duration = (episode, now) => (episode.end ?? now) - episode.start;

/** "Got cooked twice, 14m in total. Usual suspect: figma.com, top of the list 2 times." */
export function dayLine(day, formatDuration) {
  const times = day.count === 1 ? 'once' : day.count === 2 ? 'twice' : `${day.count} times`;
  let line = `Got cooked ${times}, ${formatDuration(day.totalMs)} in total.`;
  if (day.critical > 0) line += ` ${day.critical} went all the way.`;
  if (day.usualSuspect) {
    line += day.count === 1
      ? ` ${day.usualSuspect} was the heaviest.`
      : ` Usual suspect: ${day.usualSuspect}, top of the list ${day.suspectCount} times.`;
  }
  return line;
}
