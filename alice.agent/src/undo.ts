// Undo for a Claude task: puts back every file Claude edited or created during that task.
//
// How: just before Claude's FIRST edit to a file, we keep a copy of the file as it was ("before").
// After each edit we note how Claude left it ("after"). Both are saved in one small file per task
// (in ~/.alice-agent/undo), so Undo still works after a restart.
//
// Undo puts back "before" (or removes the file if Claude created it) — but ONLY if the file still
// looks exactly like Claude left it. If you or a later task changed it since, that file is skipped,
// so Undo never throws away work that isn't Claude's.
//
// Only edits made with Claude's file tools (Edit, Write) are tracked; changes made by commands
// (e.g. "npm install" or "git commit") are not.

import { randomUUID } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, unlinkSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { NEVER_TOUCH_PATHS, isInsideWorkspace } from './rules.ts';

// Files bigger than this aren't copied (they can't be undone; the list says so).
export const MAX_UNDO_BYTES = 2 * 1024 * 1024;

// One file's copies. base64 so any file (text or image) is stored exactly. null = the file didn't exist.
interface Entry { file: string; before: string | null; after: string | null; tooBig?: boolean; edited?: boolean }

// What the chat shows on the Undo button.
export interface UndoFile { file: string; change: 'edited' | 'created' | 'deleted'; canUndo: boolean }

export interface UndoResult {
  restored: string[];                          // put back as before
  removed: string[];                           // new files Claude created, removed again
  skipped: { file: string; reason: string }[]; // left alone, and why
}

const read = (full: string): string | null => (existsSync(full) ? readFileSync(full).toString('base64') : null);

export class TaskUndo {
  readonly id = randomUUID();
  private readonly entries = new Map<string, Entry>(); // key: full path, lowercase

  private readonly workspace: string; // the ALICE folder
  private readonly folder: string;    // where the undo records are saved

  constructor(workspace: string, folder: string) {
    this.workspace = workspace;
    this.folder = folder;
  }

  // Call just BEFORE an edit. Only the first time per file counts: that's how it was before the task.
  remember(file: string): void {
    const full = path.resolve(this.workspace, file);
    const key = full.toLowerCase();
    if (this.entries.has(key)) return;
    const rel = path.relative(this.workspace, full);
    let tooBig = false;
    try { tooBig = existsSync(full) && readFileSync(full).length > MAX_UNDO_BYTES; } catch { /* unreadable: treat as new */ }
    this.entries.set(key, { file: rel, before: tooBig ? null : read(full), after: null, tooBig });
  }

  // Call just AFTER an edit: notes how Claude left the file, and saves the record to disk.
  recordAfter(file: string): void {
    const full = path.resolve(this.workspace, file);
    const entry = this.entries.get(full.toLowerCase());
    if (!entry) return;
    entry.after = entry.tooBig ? null : read(full);
    entry.edited = true; // the edit really happened (a denied edit never gets here)
    this.save();
  }

  // The files this task really changed (an edit that was later reverted by Claude itself doesn't count).
  files(): UndoFile[] {
    return this.changed().map((e) => ({
      file: e.file,
      change: e.tooBig ? 'edited' : e.before === null ? 'created' : e.after === null ? 'deleted' : 'edited',
      canUndo: !e.tooBig,
    }));
  }

  private changed(): Entry[] {
    return [...this.entries.values()].filter((e) => e.edited && (e.tooBig || e.before !== e.after));
  }

  private save(): void {
    mkdirSync(this.folder, { recursive: true });
    writeFileSync(path.join(this.folder, `${this.id}.json`), JSON.stringify(this.changed()));
  }
}

// Puts the files of one task back. Runs once: the record is removed afterwards.
export function undoTask(id: string, workspace: string, folder: string): UndoResult | null {
  if (!/^[0-9a-f-]{36}$/i.test(id)) return null;
  const recordFile = path.join(folder, `${id}.json`);
  if (!existsSync(recordFile)) return null;
  const entries = JSON.parse(readFileSync(recordFile, 'utf8')) as Entry[];

  const result: UndoResult = { restored: [], removed: [], skipped: [] };
  for (const e of entries) {
    const full = path.resolve(workspace, e.file);
    // The same safety rules as Claude's own edits: never outside ALICE, never secrets or git data.
    if (!isInsideWorkspace(full, workspace) || NEVER_TOUCH_PATHS.some((p) => p.test(full))) {
      result.skipped.push({ file: e.file, reason: 'protected location' });
      continue;
    }
    if (e.tooBig) {
      result.skipped.push({ file: e.file, reason: 'too big to keep a copy of' });
      continue;
    }
    if (read(full) !== e.after) {
      result.skipped.push({ file: e.file, reason: 'changed again after Claude finished, so it was left alone' });
      continue;
    }
    if (e.before === null) {
      unlinkSync(full); // Claude created it during this task, and nobody has changed it since
      result.removed.push(e.file);
    } else {
      mkdirSync(path.dirname(full), { recursive: true });
      writeFileSync(full, Buffer.from(e.before, 'base64'));
      result.restored.push(e.file);
    }
  }
  unlinkSync(recordFile);
  return result;
}
