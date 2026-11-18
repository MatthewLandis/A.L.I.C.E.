// alice.agent — ALICE's coding worker.
//
// ALICE's C# server starts this program and talks to it over a private local connection.
// It runs Claude (via the Claude Agent SDK) on the ALICE folder, with ALICE's safety rules:
//   - reading files inside ALICE is allowed without asking
//   - every edit and every command waits for YOUR approval (an Approve/Deny card in the chat)
//   - some things are never allowed (see rules.ts), whatever you click
//   - each task has a dollar limit
//
// Endpoints (only reachable from this computer, and only with the secret token ALICE generates):
//   POST /tasks            { task }       → streams events while Claude works (server-sent events)
//   POST /approvals/:id    { approve }    → your answer to an approval card
//   GET  /health
import http from 'node:http';
import { randomUUID } from 'node:crypto';
import path from 'node:path';
import { query, type CanUseTool, type HookCallback, type PermissionResult } from '@anthropic-ai/claude-agent-sdk';
import { ALWAYS_ALLOWED_TOOLS, SDK_DENY_RULES, blockReason, describe, progressLine } from './rules.ts';

// ---------- settings (all passed in by ALICE's C# server) ----------
const PORT = Number(process.env.ALICE_AGENT_PORT ?? 5299);
const TOKEN = process.env.ALICE_AGENT_TOKEN ?? '';
const WORKSPACE = path.resolve(process.env.ALICE_WORKSPACE ?? '..');
const MODEL = process.env.ALICE_AGENT_MODEL ?? 'claude-opus-5-5';
const MAX_BUDGET_USD = Number(process.env.ALICE_AGENT_MAX_BUDGET_USD ?? 2);
const MAX_TURNS = Number(process.env.ALICE_AGENT_MAX_TURNS ?? 40);
const APPROVAL_TIMEOUT_MS = 10 * 60 * 1000; // no answer within 10 minutes = denied

if (!TOKEN || !process.env.ANTHROPIC_API_KEY) {
  console.error('alice.agent: ALICE_AGENT_TOKEN and ANTHROPIC_API_KEY must be set (ALICE.Server sets them).');
  process.exit(1);
}

// What Claude is told about its job (added to Claude Code's normal instructions).
const INSTRUCTIONS = `
You are working on A.L.I.C.E., a personal assistant app (Angular front end in alice.client,
ASP.NET Core back end in ALICE.Server, tests in ALICE.Server.Tests, this worker in alice.agent).
You were asked by ALICE on behalf of her user. Rules:
- Work only inside this folder. Every edit and command is shown to the user for approval; if one is denied,
  don't retry the same thing — adjust or explain.
- Never push to git, never touch secrets (.env, user-secrets), never delete folders.
- Keep changes small and focused on the task. Run the relevant build or tests when it makes sense.
- Finish with a short report: what you changed (file by file), what you ran and its result, and anything left to do.
  Include the important code exactly as written.
`;

// ---------- approvals: a card in ALICE's chat, answered with Approve/Deny ----------
type Pending = { resolve: (approved: boolean) => void };
const pending = new Map<string, Pending>();

function waitForApproval(id: string, signal: AbortSignal): Promise<boolean> {
  return new Promise((resolve) => {
    const done = (approved: boolean) => {
      clearTimeout(timer);
      pending.delete(id);
      resolve(approved);
    };
    const timer = setTimeout(() => done(false), APPROVAL_TIMEOUT_MS);
    signal.addEventListener('abort', () => done(false), { once: true });
    pending.set(id, { resolve: done });
  });
}

// ---------- running one task ----------
type Send = (event: Record<string, unknown>) => void;

async function runTask(task: string, send: Send, abort: AbortController): Promise<void> {
  // 1. Hard safety check before EVERY tool call (runs even for allowed tools).
  const safetyHook: HookCallback = async (input) => {
    if (input.hook_event_name !== 'PreToolUse') return {};
    const reason = blockReason(input.tool_name, (input.tool_input ?? {}) as Record<string, unknown>, WORKSPACE);
    if (reason === null) return {};
    send({ type: 'progress', text: reason });
    return { hookSpecificOutput: { hookEventName: 'PreToolUse', permissionDecision: 'deny', permissionDecisionReason: reason } };
  };

  // 2. Anything that needs permission (edits, commands, web) → ask the user.
  const askUser: CanUseTool = async (toolName, input, { signal }): Promise<PermissionResult> => {
    const id = randomUUID();
    const { title, detail } = describe(toolName, input, WORKSPACE);
    send({ type: 'approval', id, title, detail });
    const approved = await waitForApproval(id, signal);
    send({ type: 'approval_done', id, approved });
    return approved
      ? { behavior: 'allow', updatedInput: input }
      : { behavior: 'deny', message: 'The user denied this action. Do not retry it; adjust your approach or explain.' };
  };

  const run = query({
    prompt: task,
    options: {
      model: MODEL,
      cwd: WORKSPACE,
      permissionMode: 'default',            // nothing is auto-approved except the allow list below
      allowedTools: ALWAYS_ALLOWED_TOOLS,   // reading and searching inside ALICE
      disallowedTools: SDK_DENY_RULES,      // second safety layer behind the hook
      canUseTool: askUser,
      hooks: { PreToolUse: [{ hooks: [safetyHook] }] },
      settingSources: [],                   // ignore other settings files: only ALICE's rules apply
      maxBudgetUsd: MAX_BUDGET_USD,
      maxTurns: MAX_TURNS,
      abortController: abort,
      systemPrompt: { type: 'preset', preset: 'claude_code', append: INSTRUCTIONS },
    },
  });

  for await (const message of run) {
    if (message.type === 'assistant') {
      // Show what Claude is doing as it goes ("Reading chat.ts", "Running: npm test").
      for (const block of message.message.content) {
        if (block.type === 'tool_use') {
          send({ type: 'progress', text: progressLine(block.name, (block.input ?? {}) as Record<string, unknown>, WORKSPACE) });
        }
      }
    } else if (message.type === 'result') {
      const report = message.subtype === 'success'
        ? message.result
        : `Claude stopped early (${message.subtype}). ${'errors' in message ? message.errors.join(' ') : ''}`;
      send({
        type: 'done',
        report,
        isError: message.is_error,
        costUsd: message.total_cost_usd,
        turns: message.num_turns,
      });
    }
  }
}

// ---------- the little web server ALICE talks to ----------
function readJson(req: http.IncomingMessage): Promise<Record<string, unknown>> {
  return new Promise((resolve, reject) => {
    let body = '';
    req.on('data', (chunk) => (body += chunk));
    req.on('end', () => {
      try { resolve(body ? JSON.parse(body) : {}); } catch (e) { reject(e); }
    });
  });
}

const server = http.createServer(async (req, res) => {
  // Only ALICE (who knows the token) may use this.
  if (req.headers['x-alice-token'] !== TOKEN) {
    res.writeHead(401).end();
    return;
  }

  if (req.method === 'GET' && req.url === '/health') {
    res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ ok: true, workspace: WORKSPACE, model: MODEL }));
    return;
  }

  const approvalMatch = req.url?.match(/^\/approvals\/([0-9a-f-]{36})$/);
  if (req.method === 'POST' && approvalMatch) {
    const body = await readJson(req);
    const entry = pending.get(approvalMatch[1]);
    if (!entry) { res.writeHead(404).end(); return; }
    entry.resolve(body.approve === true);
    res.writeHead(204).end();
    return;
  }

  if (req.method === 'POST' && req.url === '/tasks') {
    const body = await readJson(req);
    const task = String(body.task ?? '').trim();
    if (!task) { res.writeHead(400).end('task is required'); return; }

    res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache' });
    const send: Send = (event) => res.write(`data: ${JSON.stringify(event)}\n\n`);
    const abort = new AbortController();
    res.on('close', () => abort.abort()); // ALICE disconnected (e.g. page closed): stop Claude

    try {
      send({ type: 'progress', text: `Claude (${MODEL}) started on the ALICE folder.` });
      await runTask(task, send, abort);
    } catch (err) {
      send({ type: 'error', message: err instanceof Error ? err.message : String(err) });
    } finally {
      res.end();
    }
    return;
  }

  res.writeHead(404).end();
});

// If ALICE's server goes away (e.g. Visual Studio's Stop button kills it instantly), shut down too,
// so a leftover worker never blocks the port for the next run.
const PARENT_PID = Number(process.env.ALICE_PARENT_PID ?? 0);
if (PARENT_PID > 0) {
  setInterval(() => {
    try {
      process.kill(PARENT_PID, 0); // signal 0 = "are you still there?" (doesn't actually stop it)
    } catch {
      console.log('alice.agent: ALICE.Server is gone, shutting down.');
      process.exit(0);
    }
  }, 2000).unref();
}

// 127.0.0.1 = only programs on this computer can connect.
server.on('error', (err: NodeJS.ErrnoException) => {
  if (err.code === 'EADDRINUSE') console.error(`alice.agent: port ${PORT} is already in use (an old worker still running?).`);
  else console.error('alice.agent:', err);
  process.exit(1);
});

server.listen(PORT, '127.0.0.1', () => {
  console.log(`alice.agent listening on 127.0.0.1:${PORT}, workspace ${WORKSPACE}, model ${MODEL}`);
});
