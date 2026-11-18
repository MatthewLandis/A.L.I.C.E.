// Tests for ALICE's safety rules. Run with: npm test   (inside alice.agent)
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { blockReason, describe, isInsideWorkspace } from './rules.ts';

const ROOT = 'C:\\Users\\admin\\source\\repos\\ALICE';

test('files inside ALICE are inside the workspace', () => {
  assert.equal(isInsideWorkspace(`${ROOT}\\alice.client\\src\\app\\chat\\chat.ts`, ROOT), true);
  assert.equal(isInsideWorkspace('alice.client/src/main.ts', ROOT), true); // relative paths count from ALICE
  assert.equal(isInsideWorkspace(ROOT, ROOT), true);
});

test('files outside ALICE are not, even with tricks', () => {
  assert.equal(isInsideWorkspace('C:\\Users\\admin\\Documents\\notes.txt', ROOT), false);
  assert.equal(isInsideWorkspace(`${ROOT}\\..\\other-project\\x.cs`, ROOT), false);   // ".." escape
  assert.equal(isInsideWorkspace(`${ROOT}-copy\\x.cs`, ROOT), false);                 // similar name
});

test('reading or editing outside ALICE is blocked', () => {
  assert.match(blockReason('Read', { file_path: 'C:\\Windows\\win.ini' }, ROOT) ?? '', /outside the ALICE folder/);
  assert.match(blockReason('Edit', { file_path: 'C:\\Users\\admin\\.ssh\\config' }, ROOT) ?? '', /outside/);
});

test('secrets and git data are blocked even inside ALICE', () => {
  assert.match(blockReason('Read', { file_path: `${ROOT}\\.env` }, ROOT) ?? '', /protected/);
  assert.match(blockReason('Edit', { file_path: `${ROOT}\\.git\\config` }, ROOT) ?? '', /protected/);
  assert.match(blockReason('Bash', { command: 'type %APPDATA%\\Microsoft\\UserSecrets\\x\\secrets.json' }, ROOT) ?? '', /protected/);
});

test('dangerous commands are never allowed', () => {
  for (const command of ['git push origin main', 'git reset --hard HEAD~1', 'rm -rf alice.client', 'Remove-Item -Recurse -Force .\\bin', 'rmdir /s /q x', 'dotnet user-secrets list']) {
    assert.notEqual(blockReason('Bash', { command }, ROOT), null, command);
  }
});

test('normal work is not blocked (it still needs your approval)', () => {
  assert.equal(blockReason('Edit', { file_path: `${ROOT}\\alice.client\\src\\app\\chat\\chat.ts` }, ROOT), null);
  assert.equal(blockReason('Bash', { command: 'npm test' }, ROOT), null);
  assert.equal(blockReason('Bash', { command: 'git status' }, ROOT), null);
  assert.equal(blockReason('Grep', { pattern: 'signal' }, ROOT), null);
});

test('approval cards describe the change', () => {
  const card = describe('Edit', { file_path: `${ROOT}\\alice.client\\a.ts`, old_string: 'x = 1', new_string: 'x = 2' }, ROOT);
  assert.equal(card.title, 'Edit alice.client\\a.ts');
  assert.match(card.detail, /- x = 1\n\+ x = 2/);
  assert.equal(describe('Bash', { command: 'npm test' }, ROOT).detail, 'npm test');
});
