// Tests for Undo, with real files in a temporary folder. Run with: npm test   (inside alice.agent)
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { TaskUndo, undoTask } from './undo.ts';

// Remove the temporary folders when the tests are done.
const made: string[] = [];
after(() => { for (const dir of made) rmSync(dir, { recursive: true, force: true }); });

// A fresh pretend ALICE folder (with one file) and undo folder for each test.
function setup() {
  const workspace = mkdtempSync(path.join(os.tmpdir(), 'alice-undo-'));
  const folder = path.join(workspace, '..', path.basename(workspace) + '-records');
  made.push(workspace, folder);
  writeFileSync(path.join(workspace, 'chat.css'), 'h1 { color: black; }');
  const at = (f: string) => path.join(workspace, f);
  // Pretends Claude edits a file: remember → write → recordAfter, like the hooks do.
  const edit = (undo: TaskUndo, f: string, text: string) => {
    undo.remember(f);
    writeFileSync(at(f), text);
    undo.recordAfter(f);
  };
  return { workspace, folder, at, edit };
}

test('puts edited files back and removes files Claude created', () => {
  const { workspace, folder, at, edit } = setup();
  const undo = new TaskUndo(workspace, folder);
  edit(undo, 'chat.css', 'h1 { color: red; }');
  edit(undo, 'chat.css', 'h1 { color: blue; }');   // a second edit: "before" stays the original
  edit(undo, 'new.ts', 'export const x = 1;');
  assert.deepEqual(undo.files(), [
    { file: 'chat.css', change: 'edited', canUndo: true },
    { file: 'new.ts', change: 'created', canUndo: true },
  ]);

  const result = undoTask(undo.id, workspace, folder);
  assert.deepEqual(result, { restored: ['chat.css'], removed: ['new.ts'], skipped: [] });
  assert.equal(readFileSync(at('chat.css'), 'utf8'), 'h1 { color: black; }');
  assert.equal(existsSync(at('new.ts')), false);
});

test('works once: a second Undo finds nothing', () => {
  const { workspace, folder, edit } = setup();
  const undo = new TaskUndo(workspace, folder);
  edit(undo, 'chat.css', 'changed');
  assert.ok(undoTask(undo.id, workspace, folder));
  assert.equal(undoTask(undo.id, workspace, folder), null);
});

test('never overwrites a file that was changed again after Claude', () => {
  const { workspace, folder, at, edit } = setup();
  const undo = new TaskUndo(workspace, folder);
  edit(undo, 'chat.css', 'by Claude');
  writeFileSync(at('chat.css'), 'by you, later');   // your own change afterwards

  const result = undoTask(undo.id, workspace, folder)!;
  assert.deepEqual(result.restored, []);
  assert.match(result.skipped[0].reason, /changed again/);
  assert.equal(readFileSync(at('chat.css'), 'utf8'), 'by you, later'); // kept
});

test('denied edits and edits Claude reverted itself are not listed', () => {
  const { workspace, folder, edit } = setup();
  const undo = new TaskUndo(workspace, folder);
  undo.remember('chat.css');                         // asked, but you denied it: no recordAfter
  assert.deepEqual(undo.files(), []);
  edit(undo, 'chat.css', 'h1 { color: red; }');
  edit(undo, 'chat.css', 'h1 { color: black; }');    // back to how it was
  assert.deepEqual(undo.files(), []);
});

test('unknown or malformed ids do nothing', () => {
  const { workspace, folder } = setup();
  assert.equal(undoTask('00000000-0000-0000-0000-000000000000', workspace, folder), null);
  assert.equal(undoTask('../../secrets', workspace, folder), null);
});
