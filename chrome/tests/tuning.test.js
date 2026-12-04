import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

import { MODES, derive, roundToStep } from '../src/core/tuning.js';

const GB = 1_073_741_824;
const read = (path) => readFileSync(new URL(path, import.meta.url), 'utf8');
const spec = JSON.parse(read('../src/core/tuning.json'));
const machines = JSON.parse(read('../../shared/tuning/machines.json')).machines;

const values = (result) => Object.fromEntries(Object.entries(result).map(([k, v]) => [k, v.value]));

test('the bundled sheet is a byte copy of the shared one', () => {
  assert.equal(read('../src/core/tuning.json'), read('../../shared/tuning/tuning.json'));
});

test('every sample machine gets the values the independent calculation wrote', () => {
  for (const machine of machines) {
    for (const mode of MODES) {
      assert.deepEqual(values(derive(spec, machine.ramGB * GB, mode)), machine.chromeExpected[mode], `${machine.id} ${mode}`);
    }
  }
});

test('balanced on 16 GB keeps the original defaults', () => {
  assert.deepEqual(values(derive(spec, 16 * GB)), {
    heavyMB: 800, floorMB: 200, pressureMB: 300, growthMBPerMinute: 30, idleMinutes: 20,
  });
});

test('reasons say where each number came from', () => {
  const sixteen = derive(spec, 16 * GB);
  assert.equal(sixteen.heavyMB.why, '5% of your 16 GB of memory');
  assert.equal(sixteen.heavyMB.display, '800 MB');
  assert.equal(sixteen.growthMBPerMinute.why, '2 MB/min for each GB of your 16 GB of memory');
  assert.equal(sixteen.idleMinutes.why, 'Set by Balanced mode');
  assert.equal(derive(spec, 8 * GB, 'max').heavyMB.why, '3.5% of your 8 GB of memory, raised to the 400 MB minimum');
  assert.equal(derive(spec, 192 * GB, 'light').heavyMB.why, '7.5% of your 192 GB of memory, held at the 4000 MB maximum');
  for (const value of Object.values(sixteen)) assert.ok(value.label);
});

test('an unknown memory size falls back to each minimum', () => {
  const unknown = derive(spec, null);
  assert.equal(unknown.heavyMB.value, 400);
  assert.equal(unknown.floorMB.value, 150);
});

test('exact midpoints round up', () => {
  assert.equal(roundToStep(409.6, 50), 400);
  assert.equal(roundToStep(425, 50), 450);
  assert.equal(roundToStep(10.75, 0.1), 10.8);
});

test('a sheet or mode the engine cannot apply is refused', () => {
  assert.throws(() => derive(spec, 16 * GB, 'turbo'), /unknown mode/);
  assert.throws(() => derive({}, 16 * GB), /no chrome section/);
});
