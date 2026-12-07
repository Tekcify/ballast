// System CPU from chrome.system.cpu, which works on every Chrome channel. Each
// processor reports running totals of user, kernel, idle and total time, so
// the share in use is the busy time between two readings over the time that
// passed. A first reading, or one after a processor was added, has no answer.

/** Plain totals from chrome.system.cpu.getInfo(), so they can be stored. */
export function totalsOf(info) {
  return (info?.processors ?? []).map(({ usage }) => ({ busy: usage.user + usage.kernel, total: usage.total }));
}

/** Share of all processors in use between two readings, 0 to 1, or null. */
export function cpuBetween(before, after) {
  if (!before?.length || !after?.length || before.length !== after.length) return null;
  let busy = 0;
  let total = 0;
  for (let i = 0; i < after.length; i++) {
    const dBusy = after[i].busy - before[i].busy;
    const dTotal = after[i].total - before[i].total;
    if (dTotal < 0 || dBusy < 0) return null;
    busy += dBusy;
    total += dTotal;
  }
  return total > 0 ? Math.min(Math.max(busy / total, 0), 1) : null;
}
