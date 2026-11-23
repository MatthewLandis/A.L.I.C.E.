// ALICE's safety rules for Claude. Pure functions (no SDK, no network), so they're easy to test.
import path from 'node:path';

// Never allowed, even if you click Approve. Checked by our PreToolUse hook (see server.ts),
// which runs before anything else — and also listed as SDK deny rules as a second layer.
export const NEVER_ALLOWED_COMMANDS: RegExp[] = [
  // A normal push is allowed WITH your approval card (see isGitPush). These kinds never are:
  /\bgit\s+push\b.*\s(--force(-with-lease)?|-f|--delete|-d|--mirror|--prune)\b/i, // overwrite or erase history on GitHub
  /\bgit\s+push\b.*\s\+\S/,                  // "+branch" is also a force push
  /\bgit\s+push\b.*\b(main|master)\b/i,      // main only changes by your own decision
  /\bgit\s+(reset\s+--hard|clean\s+-[a-z]*f)/i, // throws away work
  /\brm\s+(-[a-z]*r[a-z]*f|-[a-z]*f[a-z]*r)\b/i, // rm -rf
  /\bRemove-Item\b.*-Recurse/i,              // PowerShell recursive delete
  /\b(rd|rmdir)\s+\/s\b/i,                   // cmd recursive delete
  /\bformat\s+[a-z]:/i,
  /\b(dotnet\s+user-secrets|setx)\b/i,       // secrets and system settings
];

// Files Claude must never read or change, even inside the ALICE folder.
export const NEVER_TOUCH_PATHS: RegExp[] = [
  /(^|[\\/])\.env(\.|$)/i,                   // .env files hold secrets
  /[\\/]UserSecrets[\\/]/i,                  // .NET user secrets (API keys, DB password)
  /[\\/]\.git[\\/]/i,                        // git's own database
  /secrets\.json$/i,
];

// ALICE's personality files: Claude may read them but never change them, even if you click Approve.
// Brain/Identity/core.md changes only by your own hand; self.md only by your hand or her weekly reflection
// (which keeps every version). Commands that mention them are refused too (use Read or Grep to look).
export const READ_ONLY_PATHS: RegExp[] = [
  /(^|[\\/])ALICE\.Server[\\/]Brain[\\/]Identity[\\/](core|self)\.md$/i,
];
const READ_ONLY_IN_COMMANDS = /\b(core|self)\.md\b/i;

// The SDK's own deny rules (second layer behind the hook).
export const SDK_DENY_RULES = [
  'Bash(git push --force *)',
  'Bash(git push -f *)',
  'Bash(rm -rf *)',
  'Edit(/**/.env*)',
  'Read(/**/.env*)',
  'Edit(/.git/**)',
  'Edit(/**/Brain/Identity/core.md)',
  'Edit(/**/Brain/Identity/self.md)',
];

// The ONLY built-in tools Claude gets (an allow-list). Everything else Claude Code can do —
// publishing pages, notifications, scheduled jobs, messaging other sessions, sub-agents — doesn't exist for it.
export const CODING_TOOLS = ['Read', 'Glob', 'Grep', 'Edit', 'Write', 'Bash', 'PowerShell', 'WebSearch', 'WebFetch'];

// Our own checklist tool (see server.ts), as Claude sees its name.
export const CHECKLIST_TOOL = 'mcp__alice__update_checklist';
export const LOOK_TOOL = 'mcp__alice__look_at_page'; // screenshot of ALICE's own page (see look.ts)
export const PLAN_TOOL = 'mcp__alice__propose_plan';  // "plan first" tasks: shows you Claude's plan to approve

// Tools that only look around (or update the checklist, or show a plan): allowed without asking.
export const ALWAYS_ALLOWED_TOOLS = ['Read', 'Glob', 'Grep', CHECKLIST_TOOL, LOOK_TOOL, PLAN_TOOL];

// "Plan first": until you approve Claude's plan, it may only look around (the tools above).
// Everything else (edits, commands, web) is refused with this reason, before any card is shown.
export function planGateReason(toolName: string, planApproved: boolean): string | null {
  if (planApproved || ALWAYS_ALLOWED_TOOLS.includes(toolName)) return null;
  return 'Not yet: this is a plan-first task. Propose your plan with propose_plan and wait until the user approves it.';
}

// ---------- "+21 −1": how many lines a file change adds and removes ----------

export function countLines(text: string): number {
  if (text.length === 0) return 0;
  return text.split(/\r?\n/).length - (text.endsWith('\n') ? 1 : 0);
}

// Edit: the replaced text counts as removed, the new text as added (lines that stayed the same are
// subtracted from both). Write: the whole new file is added; the old file (if any) is removed.
export function changeStats(toolName: string, input: Record<string, unknown>, previousLines = 0): { added: number; removed: number } {
  if (toolName === 'Edit') {
    const before = String(input['old_string'] ?? '').split(/\r?\n/);
    const after = String(input['new_string'] ?? '').split(/\r?\n/);
    const same = before.filter((line) => after.includes(line)).length;
    return { added: after.length - same, removed: before.length - same };
  }
  if (toolName === 'Write') return { added: countLines(String(input['content'] ?? '')), removed: previousLines };
  return { added: 0, removed: 0 };
}

// True if `target` is the workspace folder itself or somewhere inside it.
export function isInsideWorkspace(target: string, workspace: string): boolean {
  const root = path.resolve(workspace).toLowerCase();
  const full = path.resolve(workspace, target).toLowerCase();
  return full === root || full.startsWith(root + path.sep);
}

// Which file or folder a tool call is about (if any).
export function pathOf(input: Record<string, unknown>): string | undefined {
  for (const key of ['file_path', 'notebook_path', 'path']) {
    const value = input[key];
    if (typeof value === 'string' && value.length > 0) return value;
  }
  return undefined;
}

// Is this command a git push? (Pushes get their own clearly worded approval card.)
export function isGitPush(command: string): boolean {
  return /\bgit\s+push\b/i.test(command);
}

// The hard safety check, run before EVERY tool call. Returns a reason to block it, or null if OK.
// currentBranch: the branch checked out right now (pushing while on main/master is blocked).
export function blockReason(toolName: string, input: Record<string, unknown>, workspace: string, currentBranch?: string): string | null {
  const target = pathOf(input);
  if (target !== undefined) {
    if (!isInsideWorkspace(target, workspace)) return `Blocked: ${target} is outside the ALICE folder.`;
    if (NEVER_TOUCH_PATHS.some((p) => p.test(target))) return `Blocked: ${target} is a protected file (secrets or git data).`;
    if (FILE_EDIT_TOOLS.includes(toolName) && READ_ONLY_PATHS.some((p) => p.test(path.resolve(workspace, target))))
      return `Blocked: ${target} is ALICE's personality; Claude may read it but never change it.`;
  }
  if (toolName === 'Bash' || toolName === 'PowerShell') {
    const command = String(input['command'] ?? '');
    const rule = NEVER_ALLOWED_COMMANDS.find((r) => r.test(command));
    if (rule) return `Blocked: this command is never allowed for ALICE's Claude (${command}).`;
    if (isGitPush(command) && /^(main|master)$/i.test(currentBranch ?? ''))
      return `Blocked: pushing while on the ${currentBranch} branch is never allowed for ALICE's Claude.`;
    if (NEVER_TOUCH_PATHS.some((p) => p.test(command))) return 'Blocked: the command touches a protected file (secrets or git data).';
    if (READ_ONLY_IN_COMMANDS.test(command))
      return "Blocked: the command mentions ALICE's personality files (core.md, self.md), which Claude may never change. Use Read or Grep to look at them.";
  }
  return null;
}

// Tools that change a file's contents (these can get "approve all edits to this file").
const FILE_EDIT_TOOLS = ['Edit', 'Write', 'NotebookEdit'];

// For a file edit: one fixed name for the file (full path, lowercase), so "chat.css" and
// "C:\...\ALICE\alice.client\...\chat.css" count as the same file. Null for anything else
// (commands, web, reads) — those can never be approved in bulk.
export function editedFile(toolName: string, input: Record<string, unknown>, workspace: string): string | null {
  if (!FILE_EDIT_TOOLS.includes(toolName)) return null;
  const file = pathOf(input);
  return file === undefined ? null : path.resolve(workspace, file).toLowerCase();
}

// A short, human-readable description of a tool call, for the approval card.
export function describe(toolName: string, input: Record<string, unknown>, workspace: string): { title: string; detail: string } {
  const rel = (p: string) => path.relative(workspace, path.resolve(workspace, p)) || '.';
  const clip = (text: string, max = 1500) => (text.length > max ? text.slice(0, max) + '\n…' : text);
  const file = pathOf(input);

  switch (toolName) {
    case 'Edit':
      return {
        title: `Edit ${rel(file ?? '?')}`,
        detail: clip(`- ${String(input['old_string'] ?? '').replaceAll('\n', '\n- ')}\n+ ${String(input['new_string'] ?? '').replaceAll('\n', '\n+ ')}`),
      };
    case 'Write':
      return { title: `Create or overwrite ${rel(file ?? '?')}`, detail: clip(String(input['content'] ?? '')) };
    case 'NotebookEdit':
      return { title: `Edit notebook ${rel(file ?? '?')}`, detail: clip(String(input['new_source'] ?? '')) };
    case 'Bash':
    case 'PowerShell': {
      const command = String(input['command'] ?? '');
      return isGitPush(command)
        ? { title: '⚠ Push to GitHub — this publishes your commits', detail: clip(command) }
        : { title: `Run a command`, detail: clip(command) };
    }
    case 'WebFetch':
      return { title: `Open a web page`, detail: String(input['url'] ?? '') };
    case 'WebSearch':
      return { title: `Search the web`, detail: String(input['query'] ?? '') };
    default:
      return { title: `Use ${toolName}`, detail: clip(JSON.stringify(input, null, 2)) };
  }
}

// One line describing what Claude is doing, for the progress list in the chat.
export function progressLine(toolName: string, input: Record<string, unknown>, workspace: string): string {
  if (toolName === LOOK_TOOL) {
    const chat = input['chatId'] !== undefined ? `, chat ${input['chatId']}` : '';
    return `Looking at the page ${String(input['page'] ?? '/')} (${input['width']}×${input['height']}${chat})`;
  }
  const file = pathOf(input);
  const where = file ? ' ' + (path.relative(workspace, path.resolve(workspace, file)) || '.') : '';
  if (toolName === 'Bash' || toolName === 'PowerShell') return `Running: ${String(input['command'] ?? '').slice(0, 120)}`;
  if (toolName === 'Grep') return `Searching for "${String(input['pattern'] ?? '')}"${where}`;
  if (toolName === 'Glob') return `Looking for files: ${String(input['pattern'] ?? '')}`;
  return `${toolName}${where}`;
}
