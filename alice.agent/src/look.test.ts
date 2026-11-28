// Tests for look_at_page's and plan-first's rules (no browser needed). Run with: npm test   (inside alice.agent)
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { clampSize, pageUrl } from './look.ts';
import { ALWAYS_ALLOWED_TOOLS, CHECKLIST_TOOL, LOOK_TOOL, PLAN_TOOL, blockReason, planGateReason, progressLine } from './rules.ts';

const APP = 'https://localhost:65476';
const ROOT = 'C:\\Users\\admin\\source\\repos\\ALICE';

test('pages of ALICE\'s app turn into full addresses', () => {
  assert.equal(pageUrl(APP, '/').href, 'https://localhost:65476/');
  assert.equal(pageUrl(APP, '/memory').href, 'https://localhost:65476/memory');
  assert.equal(pageUrl(APP, '/memory?x=1#top').href, 'https://localhost:65476/memory?x=1#top');
});

test('other websites can never be opened', () => {
  for (const page of ['https://example.com', '//example.com/x', 'example.com', '\\\\evil\\share', '/\\example.com', 'javascript:alert(1)', ''])
    assert.throws(() => pageUrl(APP, page), page);
});

test('window sizes stay between phone and big monitor', () => {
  assert.deepEqual(clampSize(1280, 800), { width: 1280, height: 800 });
  assert.deepEqual(clampSize(10, 10), { width: 320, height: 300 });
  assert.deepEqual(clampSize(9999, 9999), { width: 1920, height: 1600 });
  assert.deepEqual(clampSize(Number.NaN, 0), { width: 320, height: 300 });
});

test('plan first: only looking around until the plan is approved', () => {
  for (const tool of ['Read', 'Glob', 'Grep', LOOK_TOOL, PLAN_TOOL, CHECKLIST_TOOL])
    assert.equal(planGateReason(tool, false), null, tool);
  for (const tool of ['Edit', 'Write', 'Bash', 'PowerShell', 'WebFetch', 'WebSearch'])
    assert.match(planGateReason(tool, false) ?? '', /plan-first/, tool);
  assert.equal(planGateReason('Edit', true), null); // approved: edits go to their normal approval cards
});

test('looking at the page needs no approval and is never blocked', () => {
  assert.ok(ALWAYS_ALLOWED_TOOLS.includes(LOOK_TOOL));
  assert.equal(blockReason(LOOK_TOOL, { page: '/memory', width: 1280, height: 800 }, ROOT), null);
  assert.equal(progressLine(LOOK_TOOL, { page: '/', width: 390, height: 844, chatId: 12 }, ROOT),
    'Looking at the page / (390×844, chat 12)');
});
