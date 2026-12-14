// Heavy apps in the browser: the shared sheet (shared/heavy-apps), matched
// against open tabs by its web patterns. The Mac and Windows apps match running
// programs; here an app is the set of tabs open on it, such as every Figma file
// or every Google Doc. A tip shows only when the sheet says how it reads in a
// browser, so desktop-only advice never appears.

/** "figma.com/design/abc", lowercased: what web patterns are matched against. */
export function placeOf(url) {
  try {
    const u = new URL(url);
    if (u.protocol !== 'http:' && u.protocol !== 'https:') return '';
    return `${u.host}${u.pathname}`.toLowerCase();
  } catch {
    return '';
  }
}

/** The sheet's apps that have web patterns. */
export function webApps(sheet) {
  return (sheet?.apps ?? []).filter((app) => (app.match?.web ?? []).some((p) => p));
}

/** The first app whose web pattern is in the tab's address, or null. */
export function appForTab(tab, apps) {
  const place = placeOf(tab.url);
  if (!place) return null;
  return apps.find((app) => app.match.web.some((p) => p && place.includes(p.toLowerCase()))) ?? null;
}

/** Whether a site gets a row: its web patterns are confirmed. Support grows by release. */
export function shownOnWeb(app) {
  return Boolean(app.checked?.web);
}

/**
 * Tips that hold in a browser, worded for it, and confirmed there. Support grows
 * by release: an unconfirmed tip stays hidden rather than risk being wrong.
 */
export function webTips(app) {
  return (app.tips ?? [])
    .filter((tip) => tip.web && tip.checked?.web)
    .map((tip) => ({ kind: tip.kind, title: tip.title ?? '', body: tip.web, warning: tip.warning ?? null }));
}

/**
 * Running heavy apps, heaviest first. A process's memory is shared out among
 * its tabs evenly, so a renderer holding two Figma files and one other page
 * counts two thirds toward Figma. In tab mode there are no figures and apps
 * are ordered by how many tabs they have open.
 *
 * @returns {{app, tabs, memoryBytes: number|null, asleep: number}[]}
 */
export function heavySites(units, sheet) {
  const apps = webApps(sheet);
  if (!apps.length) return [];
  const found = new Map();
  for (const unit of units) {
    const share = unit.memoryBytes != null && unit.tabs.length ? unit.memoryBytes / unit.tabs.length : null;
    for (const tab of unit.tabs) {
      const app = appForTab(tab, apps);
      // A site not confirmed yet still claims its tabs, so they never count toward
      // a broader pattern's app; it gets a row once a release confirms it.
      if (!app || !shownOnWeb(app)) continue;
      const entry = found.get(app.id) ?? { app, tabs: [], memoryBytes: null, asleep: 0 };
      if (!entry.tabs.some((t) => t.id === tab.id)) {
        entry.tabs.push(tab);
        if (tab.discarded) entry.asleep++;
        if (share != null) entry.memoryBytes = (entry.memoryBytes ?? 0) + share;
      }
      found.set(app.id, entry);
    }
  }
  return [...found.values()]
    .map((e) => ({ ...e, memoryBytes: e.memoryBytes == null ? null : Math.round(e.memoryBytes) }))
    .sort((a, b) => (b.memoryBytes ?? 0) - (a.memoryBytes ?? 0) || b.tabs.length - a.tabs.length || a.app.name.localeCompare(b.app.name));
}

/** A site gets a row only from 1 GB, as on the Mac and Windows. */
export const FLOOR_BYTES = 1024 ** 3;

/**
 * Whether a site is heavy enough for a row. In tab mode Chrome gives no
 * figures, so nothing can be ruled out and every site stays.
 */
export function heavyEnough(entry) {
  return entry.memoryBytes == null || entry.memoryBytes >= FLOOR_BYTES;
}

/** Tabs of an app that can be put to sleep: not the one you're on, not asleep already. */
export function sleepable(entry) {
  return entry.tabs.filter((t) => !t.active && !t.discarded);
}

/** "3 tabs · 1 asleep · 2 tips", or the app's field when there is nothing else to say. */
export function glance(entry) {
  const parts = [`${entry.tabs.length} ${entry.tabs.length === 1 ? 'tab' : 'tabs'}`];
  if (entry.asleep) parts.push(`${entry.asleep} asleep`);
  const tips = webTips(entry.app).length;
  if (tips) parts.push(`${tips} ${tips === 1 ? 'tip' : 'tips'}`);
  return parts.join(' · ');
}
