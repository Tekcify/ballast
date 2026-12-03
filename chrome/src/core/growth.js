// Port of Ballast's GrowthTracker: separates a process that is simply large
// from one that is steadily growing. Serialisable so the service worker can
// keep the series in chrome.storage.session between wake-ups.

const WINDOW = 16;
const MIN_SAMPLES = 6;
const MIN_SPAN_MS = 60_000;

export class GrowthTracker {
  constructor(samples = {}) {
    /** @type {Record<string, Array<[number, number]>>} key -> [at ms, bytes] */
    this.samples = samples;
  }

  static fromJSON(json) {
    return new GrowthTracker(json && typeof json === 'object' ? json : {});
  }

  toJSON() {
    return this.samples;
  }

  /** @param {Array<{key: string, memoryBytes: number|null}>} units */
  record(units, now = Date.now()) {
    const live = new Set();
    for (const unit of units) {
      if (unit.memoryBytes == null) continue;
      live.add(unit.key);
      const series = this.samples[unit.key] ?? [];
      series.push([now, unit.memoryBytes]);
      if (series.length > WINDOW) series.splice(0, series.length - WINDOW);
      this.samples[unit.key] = series;
    }
    for (const key of Object.keys(this.samples)) {
      if (!live.has(key)) delete this.samples[key];
    }
  }

  /** Bytes per second of sustained growth, or null when the series is too
   *  short or the footprint went down at any point in the window. */
  growthRate(key) {
    const series = this.samples[key];
    if (!series || series.length < MIN_SAMPLES) return null;
    const spanMs = series[series.length - 1][0] - series[0][0];
    if (spanMs <= MIN_SPAN_MS) return null;
    for (let i = 1; i < series.length; i++) {
      if (series[i][1] < series[i - 1][1]) return null;
    }
    const delta = series[series.length - 1][1] - series[0][1];
    if (delta <= 0) return null;
    return delta / (spanMs / 1000);
  }

  observedSpan(key) {
    const series = this.samples[key];
    if (!series || series.length < 2) return 0;
    return series[series.length - 1][0] - series[0][0];
  }
}
