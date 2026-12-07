// "Freed so far", from the Mac's Wins (Model/Timeline.swift): memory handed
// back by tabs Ballast put to sleep or processes it ended, and cache clears.
// Memory counts what a process held when it left, as the desktop apps count
// what an app held when it quit; a discard that left its process running adds
// the tabs but no memory.

export const EMPTY = Object.freeze({ memoryBytes: 0, tabs: 0, ends: 0, cacheClears: 0, since: null });

export function withDefaults(wins) {
  return { ...EMPTY, ...(wins ?? {}) };
}

export function isEmpty(wins) {
  const w = withDefaults(wins);
  return !w.memoryBytes && !w.tabs && !w.ends && !w.cacheClears;
}

/** Adds one action's result. Nothing done adds nothing, and leaves "since" alone. */
export function add(wins, { memoryBytes = 0, tabs = 0, ends = 0, cacheClears = 0 }, now) {
  const w = withDefaults(wins);
  if (!memoryBytes && !tabs && !ends && !cacheClears) return w;
  return {
    memoryBytes: w.memoryBytes + Math.max(memoryBytes, 0),
    tabs: w.tabs + tabs,
    ends: w.ends + ends,
    cacheClears: w.cacheClears + cacheClears,
    since: w.since ?? now,
  };
}
