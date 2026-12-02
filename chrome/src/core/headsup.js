// Port of Ballast.Core.HeadsUpPolicy: one warning sample is a blip, two in a
// row or one critical sample shows the heads-up, a dismissed one stays quiet
// for the cooldown unless pressure escalates, and a snooze holds even at
// critical. State is plain data so it survives service worker restarts.

import { Pressure } from './pressure.js';

export const Decision = Object.freeze({ None: 'none', Present: 'present', Recover: 'recover' });

export class HeadsUpPolicy {
  constructor(state = {}) {
    this.strained = state.strained ?? 0;
    this.calm = state.calm ?? 0;
    this.lastShownAt = state.lastShownAt ?? null;
    this.lastShownLevel = state.lastShownLevel ?? Pressure.Normal;
    this.snoozedUntil = state.snoozedUntil ?? null;
    this.cooldownMs = state.cooldownMs ?? 15 * 60_000;
  }

  toJSON() {
    return {
      strained: this.strained,
      calm: this.calm,
      lastShownAt: this.lastShownAt,
      lastShownLevel: this.lastShownLevel,
      snoozedUntil: this.snoozedUntil,
      cooldownMs: this.cooldownMs,
    };
  }

  observe(pressure, isVisible, now) {
    if (pressure <= Pressure.Normal) {
      this.strained = 0;
      this.calm++;
      return isVisible && this.calm >= 2 ? Decision.Recover : Decision.None;
    }

    this.calm = 0;
    this.strained++;
    if (isVisible) {
      this.lastShownLevel = Math.max(this.lastShownLevel, pressure);
      return Decision.None;
    }
    if (this.snoozedUntil != null && now < this.snoozedUntil) return Decision.None;
    if (pressure !== Pressure.Critical && this.strained < 2) return Decision.None;
    if (this.lastShownAt != null && now - this.lastShownAt < this.cooldownMs && pressure <= this.lastShownLevel) {
      return Decision.None;
    }

    this.lastShownAt = now;
    this.lastShownLevel = pressure;
    return Decision.Present;
  }

  snooze(durationMs, now) {
    this.snoozedUntil = now + durationMs;
  }

  dismissed(pressure, now) {
    this.lastShownAt = now;
    this.lastShownLevel = Math.max(this.lastShownLevel, pressure);
  }
}
