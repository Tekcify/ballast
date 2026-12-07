// Spike snapshots, from the Mac's SpikeRecorder (Model/Vitals.swift): when
// memory pressure leaves normal or the processor is pinned, save what Chrome
// looked like, at most once every 15 minutes, keeping the newest 20. Names and
// figures only: sites by host, never a page title or a full address.

import { Pressure } from './pressure.js';

export const COOLDOWN_MS = 15 * 60_000;
export const KEEP = 20;
export const HOT_CPU = 0.9;
const TOP = 10;

/** Why now is worth a snapshot, or an empty list. */
export function reasons({ pressure, cpu }) {
  const out = [];
  if (pressure === Pressure.Critical) out.push('memory pressure critical');
  else if (pressure > Pressure.Normal) out.push('memory pressure warning');
  if (cpu != null && cpu >= HOT_CPU) out.push(`processor at ${Math.round(cpu * 100)}%`);
  return out;
}

/** True when a snapshot is due: something is wrong and the last one is old enough. */
export function due(why, lastSavedAt, now) {
  return why.length > 0 && (lastSavedAt == null || now - lastSavedAt >= COOLDOWN_MS);
}

/**
 * The snapshot itself. A unit is named by its tabs' hosts, which is what the
 * panel already calls it; units without memory figures (tab mode) are listed
 * by name only.
 */
export function snapshotOf({ now, why, pressure, memory, chromeBytes, cpu, units }) {
  const total = memory?.capacity ?? 0;
  const used = total ? total - (memory.availableCapacity ?? 0) : 0;
  const heaviest = [...units]
    .sort((a, b) => (b.memoryBytes ?? 0) - (a.memoryBytes ?? 0))
    .slice(0, TOP)
    .map((u) => ({
      name: u.ignoreKey || u.name,
      type: u.type,
      memoryBytes: u.memoryBytes ?? null,
      cpuPercent: u.cpu ?? null,
      tabs: u.tabs.length,
    }));
  return { at: new Date(now).toISOString(), reasons: why, pressure, usedBytes: used, totalBytes: total, chromeBytes: chromeBytes ?? null, cpu: cpu ?? null, units: heaviest };
}

/** Adds a snapshot, keeping only the newest KEEP. */
export function keep(saved, snapshot) {
  return [...(saved ?? []), snapshot].slice(-KEEP);
}
