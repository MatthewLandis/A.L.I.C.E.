// ALICE's safety rules for Claude. Pure functions (no SDK, no network), so they're easy to test.
import path from 'node:path';

// Never allowed, even if you click Approve. Checked by our PreToolUse hook (see server.ts),
// which runs before anything else — and also listed as SDK deny rules as a second layer.
export const NEVER_ALLOWED_COMMANDS: RegExp[] = [
  /\bgit\s+push\b/i,                         // changes reach GitHub only when YOU push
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

// The SDK's own deny rules (second layer behind the hook).
export const SDK_DENY_RULES = [
  'Bash(git push *)',
  'Bash(git push)',
  'Bash(rm -rf *)',
  'Edit(/**/.env*)',
  'Read(/**/.env*)',
  'Edit(/.git/**)',
];

// Tools that only look around: allowed without asking (inside the ALICE folder).
export const ALWAYS_ALLOWED_TOOLS = ['Read', 'Glob', 'Grep'];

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

// The hard safety check, run before EVERY tool call. Returns a reason to block it, or null if OK.
export function blockReason(toolName: string, input: Record<string, unknown>, workspace: string): string | null {
  const target = pathOf(input);
  if (target !== undefined) {
    if (!isInsideWorkspace(target, workspace)) return `Blocked: ${target} is outside the ALICE folder.`;
    if (NEVER_TOUCH_PATHS.some((p) => p.test(target))) return `Blocked: ${target} is a protected file (secrets or git data).`;
  }
  if (toolName === 'Bash' || toolName === 'PowerShell') {
    const command = String(input['command'] ?? '');
    const rule = NEVER_ALLOWED_COMMANDS.find((r) => r.test(command));
    if (rule) return `Blocked: this command is never allowed for ALICE's Claude (${command}).`;
    if (NEVER_TOUCH_PATHS.some((p) => p.test(command))) return 'Blocked: the command touches a protected file (secrets or git data).';
  }
  return null;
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
    case 'PowerShell':
      return { title: `Run a command`, detail: clip(String(input['command'] ?? '')) };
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
  const file = pathOf(input);
  const where = file ? ' ' + (path.relative(workspace, path.resolve(workspace, file)) || '.') : '';
  if (toolName === 'Bash' || toolName === 'PowerShell') return `Running: ${String(input['command'] ?? '').slice(0, 120)}`;
  if (toolName === 'Grep') return `Searching for "${String(input['pattern'] ?? '')}"${where}`;
  if (toolName === 'Glob') return `Looking for files: ${String(input['pattern'] ?? '')}`;
  return `${toolName}${where}`;
}
