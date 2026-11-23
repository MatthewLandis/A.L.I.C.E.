// Tests for ALICE's safety rules. Run with: npm test   (inside alice.agent)
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  ALWAYS_ALLOWED_TOOLS, CHECKLIST_TOOL, CODING_TOOLS,
  blockReason, changeStats, countLines, describe, editedFile, isInsideWorkspace,
} from './rules.ts';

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

test("ALICE's personality files can be read but never changed, even when approved", () => {
  for (const file of [`${ROOT}\\ALICE.Server\\Brain\\Identity\\core.md`, 'ALICE.Server/Brain/Identity/self.md']) {
    assert.equal(blockReason('Read', { file_path: file }, ROOT), null, file);
    assert.match(blockReason('Edit', { file_path: file, old_string: 'a', new_string: 'b' }, ROOT) ?? '', /personality/, file);
    assert.match(blockReason('Write', { file_path: file, content: 'x' }, ROOT) ?? '', /personality/, file);
  }
  assert.match(blockReason('Bash', { command: 'echo hi > ALICE.Server/Brain/Identity/self.md' }, ROOT) ?? '', /personality/);
  assert.match(blockReason('PowerShell', { command: 'Set-Content ALICE.Server\\Brain\\Identity\\core.md x' }, ROOT) ?? '', /personality/);
  // Other files in Brain, and files that only look similar, are still editable.
  assert.equal(blockReason('Edit', { file_path: 'ALICE.Server/Brain/Identity/SelfModel.cs' }, ROOT), null);
  assert.equal(blockReason('Edit', { file_path: 'docs/myself.md' }, ROOT), null);
});

test('a normal push is allowed (it gets an approval card), risky pushes never are', () => {
  const branch = 'feature/chat-ui';
  assert.equal(blockReason('Bash', { command: 'git push' }, ROOT, branch), null);
  assert.equal(blockReason('Bash', { command: 'git push origin feature/chat-ui' }, ROOT, branch), null);
  for (const command of ['git push --force', 'git push -f origin x', 'git push --force-with-lease', 'git push origin +feature/x',
    'git push origin --delete feature/x', 'git push --mirror', 'git push origin main', 'git push origin HEAD:master'])
    assert.notEqual(blockReason('Bash', { command }, ROOT, branch), null, command);
  // on main itself, even a plain "git push" is blocked
  assert.match(blockReason('Bash', { command: 'git push' }, ROOT, 'main') ?? '', /main branch/);
  // and the card says clearly what it is
  assert.match(describe('Bash', { command: 'git push' }, ROOT).title, /Push to GitHub/);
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

test('only file edits can be approved per file, and paths are compared reliably', () => {
  const css = editedFile('Edit', { file_path: `${ROOT}\\alice.client\\src\\app\\chat\\chat.css` }, ROOT);
  assert.equal(editedFile('Write', { file_path: 'alice.client/src/app/chat/CHAT.css' }, ROOT), css); // same file, other spelling
  assert.notEqual(editedFile('Edit', { file_path: 'alice.client/src/app/chat/chat.html' }, ROOT), css);
  assert.equal(editedFile('Bash', { command: 'echo x > chat.css' }, ROOT), null);  // commands: never in bulk
  assert.equal(editedFile('Read', { file_path: 'chat.css' }, ROOT), null);
});

test('counts lines added and removed like "+21 −1"', () => {
  // Edit: one line changed (counts as 1 removed + 1 added), one unchanged line ignored
  assert.deepEqual(changeStats('Edit', { old_string: 'h1 {\n  color: red;', new_string: 'h1 {\n  color: blue;\n  margin: 0;' }), { added: 2, removed: 1 });
  // Write: whole new file added, old file removed
  assert.deepEqual(changeStats('Write', { content: 'a\nb\nc\n' }, 5), { added: 3, removed: 5 });
  assert.equal(countLines(''), 0);
  assert.equal(countLines('one line'), 1);
  assert.deepEqual(changeStats('Bash', { command: 'npm test' }), { added: 0, removed: 0 });
});

test('Claude only gets coding tools (allow-list)', () => {
  for (const risky of ['Artifact', 'PushNotification', 'RemoteTrigger', 'SendMessage', 'CronCreate', 'ScheduleWakeup', 'Task', 'Skill'])
    assert.equal(CODING_TOOLS.includes(risky), false, risky);
  assert.ok(ALWAYS_ALLOWED_TOOLS.includes(CHECKLIST_TOOL)); // updating the checklist never needs a card
  assert.equal(ALWAYS_ALLOWED_TOOLS.includes('Edit'), false);  // editing always does
});

test('approval cards describe the change', () => {
  const card = describe('Edit', { file_path: `${ROOT}\\alice.client\\a.ts`, old_string: 'x = 1', new_string: 'x = 2' }, ROOT);
  assert.equal(card.title, 'Edit alice.client\\a.ts');
  assert.match(card.detail, /- x = 1\n\+ x = 2/);
  assert.equal(describe('Bash', { command: 'npm test' }, ROOT).detail, 'npm test');
});
