// Run with: node --test chrome/tests
import { test } from 'node:test';
import assert from 'node:assert/strict';

import { bytes, badgeBytes, duration, rate } from '../src/core/fmt.js';
import { Pressure, pressureOf } from '../src/core/pressure.js';
import { GrowthTracker } from '../src/core/growth.js';
import { Decision, HeadsUpPolicy } from '../src/core/headsup.js';

const GB = 1_073_741_824;
const MB = 1_048_576;

test('bytes formats like Ballast.Core.Fmt', () => {
  assert.equal(bytes(512 * MB), '512 MB');
  assert.equal(bytes(1.5 * GB), '1.5 GB');
  assert.equal(bytes(12.4 * GB), '12 GB');
  assert.equal(bytes(900 * 1024), '900 KB');
  assert.equal(bytes(null), '—');
  assert.equal(rate((120 * MB) / 60), '120 MB/min');
});

test('badge text fits in four characters', () => {
  assert.equal(badgeBytes(1.84 * GB), '1.8G');
  assert.equal(badgeBytes(12 * GB), '12G');
  assert.equal(badgeBytes(820 * MB), '820M');
});

test('duration matches the desktop rounding', () => {
  assert.equal(duration(45_000), '45s');
  assert.equal(duration(30 * 60_000), '30m');
  assert.equal(duration(3 * 3_600_000), '3h');
  assert.equal(duration(72 * 3_600_000), '3d');
});

test('pressure uses the Windows available-memory thresholds', () => {
  assert.equal(pressureOf({ capacity: 100, availableCapacity: 50 }), Pressure.Normal);
  assert.equal(pressureOf({ capacity: 100, availableCapacity: 11 }), Pressure.Warning);
  assert.equal(pressureOf({ capacity: 100, availableCapacity: 4 }), Pressure.Critical);
  assert.equal(pressureOf(null), Pressure.Normal);
});

// GrowthTracker

const unit = (key, mb) => ({ key, memoryBytes: mb * MB });

test('growth needs six samples over more than a minute', () => {
  const g = new GrowthTracker();
  for (let i = 0; i < 5; i++) g.record([unit('a', 100 + i * 50)], i * 30_000);
  assert.equal(g.growthRate('a'), null);
  g.record([unit('a', 400)], 5 * 30_000);
  assert.ok(g.growthRate('a') > 0);
});

test('any drop in the window means it is not a leak', () => {
  const g = new GrowthTracker();
  [100, 150, 200, 190, 250, 300, 350].forEach((mb, i) => g.record([unit('a', mb)], i * 30_000));
  assert.equal(g.growthRate('a'), null);
});

test('steady growth reports bytes per second and survives a round trip', () => {
  const g = new GrowthTracker();
  for (let i = 0; i < 8; i++) g.record([unit('a', 200 + i * 20)], i * 30_000);
  const restored = GrowthTracker.fromJSON(JSON.parse(JSON.stringify(g.toJSON())));
  const perMinute = (restored.growthRate('a') * 60) / MB;
  assert.ok(Math.abs(perMinute - 40) < 0.01, `expected 40 MB/min, got ${perMinute}`);
  assert.equal(restored.observedSpan('a'), 7 * 30_000);
});

test('a process that goes away is forgotten', () => {
  const g = new GrowthTracker();
  g.record([unit('a', 100), unit('b', 100)], 0);
  g.record([unit('b', 100)], 30_000);
  assert.deepEqual(Object.keys(g.toJSON()), ['b']);
});

// HeadsUpPolicy, ported case for case from HeadsUpPolicyTests.cs

const at = (s) => s * 1000;

test('one warning sample is treated as a blip', () => {
  const p = new HeadsUpPolicy();
  assert.equal(p.observe(Pressure.Warning, false, at(0)), Decision.None);
  assert.equal(p.observe(Pressure.Normal, false, at(5)), Decision.None);
  assert.equal(p.observe(Pressure.Warning, false, at(10)), Decision.None);
});

test('sustained warning presents', () => {
  const p = new HeadsUpPolicy();
  assert.equal(p.observe(Pressure.Warning, false, at(0)), Decision.None);
  assert.equal(p.observe(Pressure.Warning, false, at(5)), Decision.Present);
});

test('critical presents immediately', () => {
  assert.equal(new HeadsUpPolicy().observe(Pressure.Critical, false, at(0)), Decision.Present);
});

test('a dismissed heads-up stays quiet during the cooldown', () => {
  const p = new HeadsUpPolicy();
  p.observe(Pressure.Warning, false, at(0));
  assert.equal(p.observe(Pressure.Warning, false, at(5)), Decision.Present);
  assert.equal(p.observe(Pressure.Warning, false, at(60)), Decision.None);
  assert.equal(p.observe(Pressure.Warning, false, at(16 * 60)), Decision.Present);
});

test('escalation breaks through the cooldown', () => {
  const p = new HeadsUpPolicy();
  p.observe(Pressure.Warning, false, at(0));
  assert.equal(p.observe(Pressure.Warning, false, at(5)), Decision.Present);
  assert.equal(p.observe(Pressure.Critical, false, at(30)), Decision.Present);
});

test('snooze holds even at critical', () => {
  const p = new HeadsUpPolicy();
  p.snooze(3_600_000, at(0));
  assert.equal(p.observe(Pressure.Critical, false, at(10)), Decision.None);
  assert.equal(p.observe(Pressure.Critical, false, at(3601)), Decision.Present);
});

test('dismissing a heads-up shown outside the policy starts the cooldown', () => {
  const p = new HeadsUpPolicy();
  p.observe(Pressure.Warning, true, at(0));
  p.dismissed(Pressure.Warning, at(1));
  assert.equal(p.observe(Pressure.Warning, false, at(5)), Decision.None);
  assert.equal(p.observe(Pressure.Warning, false, at(10)), Decision.None);
  assert.equal(p.observe(Pressure.Critical, false, at(15)), Decision.Present);
});

test('a visible heads-up recovers after two calm samples', () => {
  const p = new HeadsUpPolicy();
  assert.equal(p.observe(Pressure.Critical, false, at(0)), Decision.Present);
  assert.equal(p.observe(Pressure.Normal, true, at(5)), Decision.None);
  assert.equal(p.observe(Pressure.Normal, true, at(10)), Decision.Recover);
});

test('policy state survives a service worker restart', () => {
  const p = new HeadsUpPolicy();
  p.observe(Pressure.Warning, false, at(0));
  const restored = new HeadsUpPolicy(JSON.parse(JSON.stringify(p.toJSON())));
  assert.equal(restored.observe(Pressure.Warning, false, at(5)), Decision.Present);
});
