// Which installed extensions run on every site. Pure: takes what
// chrome.management.getAll() returns, so it is tested in Node.

/** Host patterns that reach every site. */
const EVERY_SITE = new Set(['<all_urls>', '*://*/*', 'http://*/*', 'https://*/*', '*://*/', 'http://*/', 'https://*/']);

export const runsEverywhere = (hostPermissions = []) => hostPermissions.some((pattern) => EVERY_SITE.has(pattern));

/**
 * Enabled extensions with access to every site, biggest reach first, then by
 * name. Ballast itself, apps and themes are left out.
 * @returns {{ id: string, name: string, settingsUrl: string }[]}
 */
export function everySiteExtensions(extensions, selfId) {
  return extensions
    .filter((e) => e.enabled && e.type === 'extension' && e.id !== selfId && runsEverywhere(e.hostPermissions))
    .map((e) => ({ id: e.id, name: e.shortName || e.name, settingsUrl: `chrome://extensions/?id=${e.id}` }))
    .sort((a, b) => a.name.localeCompare(b.name));
}

/** One sentence for the top of the list. */
export function auditLine(found, total) {
  if (total === 0) return 'No other extensions are on.';
  if (found.length === 0) return `None of your ${total} extensions run on every site.`;
  const some = found.length === 1 ? '1 of your extensions runs' : `${found.length} of your ${total} extensions run`;
  return `${some} on every site you open, in every tab. Set the ones you only need sometimes to On click under Site access.`;
}
