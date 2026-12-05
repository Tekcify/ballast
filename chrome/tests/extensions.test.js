import { test } from 'node:test';
import assert from 'node:assert/strict';

import { auditLine, everySiteExtensions, runsEverywhere } from '../src/core/extensions.js';

const ext = (id, name, hostPermissions, extra = {}) => ({ id, name, enabled: true, type: 'extension', hostPermissions, ...extra });

test('broad host patterns count as every site', () => {
  assert.ok(runsEverywhere(['<all_urls>']));
  assert.ok(runsEverywhere(['https://*/*', 'storage']));
  assert.ok(!runsEverywhere(['https://github.com/*']));
  assert.ok(!runsEverywhere());
});

test('lists enabled extensions with every-site access, by name, without Ballast', () => {
  const found = everySiteExtensions([
    ext('b', 'Grammar helper', ['<all_urls>']),
    ext('a', 'Ad blocker', ['*://*/*']),
    ext('c', 'GitHub tweaks', ['https://github.com/*']),
    ext('d', 'Old one', ['<all_urls>'], { enabled: false }),
    ext('e', 'A theme', ['<all_urls>'], { type: 'theme' }),
    ext('self', 'Ballast for Chrome', ['<all_urls>']),
  ], 'self');
  assert.deepEqual(found.map((f) => f.name), ['Ad blocker', 'Grammar helper']);
  assert.equal(found[0].settingsUrl, 'chrome://extensions/?id=a');
});

test('the summary line counts plainly', () => {
  assert.equal(auditLine([], 0), 'No other extensions are on.');
  assert.equal(auditLine([], 4), 'None of your 4 extensions run on every site.');
  assert.match(auditLine([{}, {}], 7), /^2 of your 7 extensions run on every site/);
  assert.match(auditLine([{}], 1), /^1 of your extensions runs/);
});
