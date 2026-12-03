// Port of Ballast.Core.Fmt so the extension prints sizes and durations the
// same way the desktop apps do.

const GB = 1_073_741_824;
const MB = 1_048_576;

export function bytes(value) {
  if (value == null || Number.isNaN(value)) return '—';
  const gb = value / GB;
  if (gb >= 10) return `${gb.toFixed(0)} GB`;
  if (gb >= 1) return `${gb.toFixed(1)} GB`;
  const mb = value / MB;
  if (mb >= 1) return `${mb.toFixed(0)} MB`;
  return `${Math.max(value / 1024, 0).toFixed(0)} KB`;
}

/** Four characters at most, for the toolbar badge. */
export function badgeBytes(value) {
  const gb = value / GB;
  if (gb >= 10) return `${gb.toFixed(0)}G`;
  if (gb >= 1) return `${gb.toFixed(1)}G`;
  return `${Math.round(value / MB)}M`;
}

export function rate(bytesPerSecond) {
  return `${bytes(bytesPerSecond * 60)}/min`;
}

export function percent(fraction) {
  return `${Math.round(fraction * 100)}%`;
}

export function duration(ms) {
  const s = Math.floor(Math.max(ms, 0) / 1000);
  if (s < 90) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 90) return `${m}m`;
  const h = Math.floor(m / 60);
  if (h < 48) return `${h}h`;
  return `${Math.floor(h / 24)}d`;
}

export function plural(count, noun, pluralNoun) {
  return `${count} ${count === 1 ? noun : pluralNoun ?? `${noun}s`}`;
}

export function sentence(clauses) {
  if (clauses.length <= 1) return clauses[0] ?? '';
  return `${clauses.slice(0, -1).join(', ')} and ${clauses[clauses.length - 1]}`;
}
