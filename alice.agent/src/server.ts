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
//   POST /tasks            { task, resume? } → streams events while Claude works (server-sent events);
//                                              resume = an earlier task's sessionId to continue
//   POST /approvals/:id    { approve, allEditsToFile? } → your answer to an approval card
//   GET  /health
import http from 'node:http';
import { randomUUID } from 'node:crypto';
import path from 'node:path';
import os from 'node:os';
import { readFileSync } from 'node:fs';
import { execSync } from 'node:child_process';
import { createSdkMcpServer, query, tool, type CanUseTool, type HookCallback, type PermissionResult } from '@anthropic-ai/claude-agent-sdk';
import { z } from 'zod';
import { lookAtPage } from './look.ts';
import { TaskUndo, undoTask } from './undo.ts';
import {
  ALWAYS_ALLOWED_TOOLS, CHECKLIST_TOOL, CODING_TOOLS, PLAN_TOOL, SDK_DENY_RULES,
  blockReason, changeStats, countLines, describe, editedFile, isGitPush, pathOf, planGateReason, progressLine,
} from './rules.ts';

// ---------- settings (all passed in by ALICE's C# server) ----------
const PORT = Number(process.env.ALICE_AGENT_PORT ?? 5299);
const TOKEN = process.env.ALICE_AGENT_TOKEN ?? '';
const WORKSPACE = path.resolve(process.env.ALICE_WORKSPACE ?? '..');
const MODEL = process.env.ALICE_AGENT_MODEL ?? 'claude-opus-5-5';
const MAX_BUDGET_USD = Number(process.env.ALICE_AGENT_MAX_BUDGET_USD ?? 2);
const MAX_TURNS = Number(process.env.ALICE_AGENT_MAX_TURNS ?? 40);
const APPROVAL_TIMEOUT_MS = 10 * 60 * 1000; // no answer within 10 minutes = denied
// Where Claude's task sessions are saved (so a later task can continue one). Outside the project, not in git.
// ALICE's running app, for look_at_page (Visual Studio's dev server by default).
const APP_URL = process.env.ALICE_APP_URL ?? 'https://localhost:65476';
const SESSIONS_DIR = process.env.ALICE_AGENT_HOME ?? path.join(os.homedir(), '.alice-agent');
const UNDO_DIR = path.join(SESSIONS_DIR, 'undo'); // copies of files from before each task (see undo.ts)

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
- Only push to git (GitHub) when the task asks you to; the user approves every push. Never force-push,
  never push to or from main/master. Never touch secrets (.env, user-secrets), never delete folders.
- Keep changes small and focused on the task. Run the relevant build or tests when it makes sense.
- For changes to how the app looks, use look_at_page to see the result (and the page before, if it helps),
  and fix what looks wrong. Mention what you saw in your report.
- For any task with more than one step, call update_checklist first with all the steps, and update it as you go.
- Before each step, write one or two short sentences saying what you're about to do and why — the user reads
  them live, like a narration.
- Finish with a short report: what you changed (file by file), what you ran and its result, and anything left to do.
  Include the important code exactly as written.
`;

// Put in front of the task when ALICE asks for a plan first.
const PLAN_FIRST_NOTE = `PLAN FIRST. Before changing anything, look around (read, search, look_at_page), then call
propose_plan with a clear plan in Markdown: what you'll change, in which files, and why, and how you'll check it.
Edits and commands are refused until the user approves the plan. If the user suggests changes, revise the plan and
propose it again. If the plan is rejected, stop and report that nothing was changed.

The task:
`;

// ---------- approvals: a card in ALICE's chat ----------
// 'approve'      = Approve (just this one)
// 'approve_file' = Approve all edits to THIS file, for the rest of this task
// 'deny'         = Deny (also: no answer in 10 minutes, or the page was closed)
type Decision = 'approve' | 'approve_file' | 'deny';
// feedback: what you typed on a plan card ("Suggest changes"), if anything.
type Answer = { decision: Decision; feedback?: string };
type Pending = { resolve: (answer: Answer) => void };
const pending = new Map<string, Pending>();

// Undo ids of tasks that are running right now (they can't be undone until they finish or stop).
const runningTasks = new Set<string>();

function waitForApproval(id: string, signal: AbortSignal): Promise<Answer> {
  return new Promise((resolve) => {
    const done = (answer: Answer) => {
      clearTimeout(timer);
      pending.delete(id);
      resolve(answer);
    };
    const timer = setTimeout(() => done({ decision: 'deny' }), APPROVAL_TIMEOUT_MS);
    signal.addEventListener('abort', () => done({ decision: 'deny' }), { once: true });
    pending.set(id, { resolve: done });
  });
}

// Runs a read-only git command in the ALICE folder; returns its output, or undefined if it failed.
function git(args: string): string | undefined {
  try {
    return execSync(`git ${args}`, { cwd: WORKSPACE, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim();
  } catch {
    return undefined;
  }
}

// ---------- running one task ----------
type Send = (event: Record<string, unknown>) => void;

// resume: an earlier session to continue (or undefined for a fresh start).
// state.started becomes true once Claude has actually begun (used to decide whether a retry is safe).
// planFirst: Claude may only look around until you approve its plan (see propose_plan below).
async function runTask(task: string, send: Send, abort: AbortController, resume: string | undefined,
  state: { started: boolean }, planFirst: boolean): Promise<void> {
  let planApproved = !planFirst;

  // 1. Hard safety check before EVERY tool call (runs even for allowed tools).
  const safetyHook: HookCallback = async (input) => {
    if (input.hook_event_name !== 'PreToolUse') return {};
    const toolInput = (input.tool_input ?? {}) as Record<string, unknown>;
    const branch = isGitPush(String(toolInput['command'] ?? '')) ? git('rev-parse --abbrev-ref HEAD') : undefined;
    const reason = planGateReason(input.tool_name, planApproved) ?? blockReason(input.tool_name, toolInput, WORKSPACE, branch);
    if (reason === null) return {};
    send({ type: 'progress', text: reason });
    return { hookSpecificOutput: { hookEventName: 'PreToolUse', permissionDecision: 'deny', permissionDecisionReason: reason } };
  };

  // Files you clicked "Approve all edits to this file" for — this task only.
  const approvedFiles = new Set<string>();

  // 2. Anything that needs permission (edits, commands, web) → ask the user.
  const askUser: CanUseTool = async (toolName, input, { signal }): Promise<PermissionResult> => {
    let { title, detail } = describe(toolName, input, WORKSPACE);
    // A push card shows exactly what would be published: the branch and the commits not on GitHub yet.
    if (isGitPush(String(input['command'] ?? ''))) {
      const branch = git('rev-parse --abbrev-ref HEAD') ?? '?';
      const commits = git('log --oneline @{u}..HEAD') ?? git('log --oneline -5');
      detail += `\n\nBranch: ${branch}\nCommits that would be published:\n${commits || '(none: nothing new to push)'}`;
    }
    const file = editedFile(toolName, input, WORKSPACE);   // null for commands, web, etc.
    const allow: PermissionResult = { behavior: 'allow', updatedInput: input };

    // Already approved for this file: no card, but always say so in the progress list.
    if (file !== null && approvedFiles.has(file)) {
      send({ type: 'progress', text: `Auto-approved: ${title} (you allowed all edits to this file)` });
      return allow;
    }

    const id = randomUUID();
    // "file" tells the chat to offer the third button — only for file edits.
    send({ type: 'approval', id, title, detail, file: file === null ? null : path.relative(WORKSPACE, file) });
    const { decision } = await waitForApproval(id, signal);
    if (decision === 'approve_file' && file !== null)
      approvedFiles.add(file);
    send({ type: 'approval_done', id, approved: decision !== 'deny', allFile: decision === 'approve_file' });

    return decision === 'deny'
      ? { behavior: 'deny', message: 'The user denied this action. Do not retry it; adjust your approach or explain.' }
      : allow;
  };

  // 3. Claude's checklist: our own small tool. Claude sends the whole list each time it changes,
  //    and the chat shows it (✔ done, ◌ in progress, ○ to do).
  const checklistServer = createSdkMcpServer({
    name: 'alice',
    tools: [
      tool(
        'update_checklist',
        'Show the user your plan as a checklist. Call it at the start of a multi-step task with every step, ' +
          'then again whenever a step starts or finishes. Send the WHOLE list every time.',
        {
          items: z.array(z.object({
            text: z.string().describe('The step, e.g. "Add bubble styles to chat.css"'),
            status: z.enum(['pending', 'in_progress', 'completed']),
          })),
        },
        async ({ items }) => {
          send({ type: 'checklist', items });
          return { content: [{ type: 'text', text: 'Checklist updated.' }] };
        },
      ),
      // "Plan first": Claude shows its plan on a card; you approve it, suggest changes, or reject it.
      tool(
        'propose_plan',
        'Show the user your plan for this task and wait for their answer. Use it in plan-first tasks before changing ' +
          'anything. Write the plan in Markdown: what you will change, in which files, and why; and how you will check it.',
        { plan: z.string().describe('The plan, in Markdown') },
        async ({ plan }) => {
          if (planApproved)
            return { content: [{ type: 'text', text: 'Your plan is already approved (or this task needs none). Go ahead.' }] };
          const id = randomUUID();
          send({ type: 'approval', id, title: "Claude's plan", detail: plan, file: null, kind: 'plan' });
          const { decision, feedback } = await waitForApproval(id, abort.signal);
          send({ type: 'approval_done', id, approved: decision !== 'deny', feedback });
          if (decision !== 'deny') {
            planApproved = true;
            return { content: [{ type: 'text', text: 'The user approved the plan. Carry it out now (each edit and command is still approved separately).' }] };
          }
          return {
            content: [{
              type: 'text',
              text: feedback
                ? `The user wants changes to the plan:\n${feedback}\nRevise the plan and call propose_plan again. Don't change anything yet.`
                : "The user rejected the plan. Don't change anything; stop and briefly report that nothing was changed.",
            }],
          };
        },
      ),
      // Claude's eyes: a screenshot of ALICE's running app (see look.ts). Only looks, never clicks.
      tool(
        'look_at_page',
        `Take a screenshot of ALICE's running app (${APP_URL}) to SEE how a page looks, e.g. after a style change. ` +
          'Also lists console errors. The dev server reloads after each edit, so you see your changes right away. ' +
          'Use width 390 to check a phone layout.',
        {
          page: z.string().describe('Path on the app: "/" for the chat, "/memory" for the Memory page'),
          width: z.number().describe('Window width in pixels, e.g. 1280 (desktop) or 390 (phone)'),
          height: z.number().describe('Window height in pixels, e.g. 800'),
          chatId: z.number().optional().describe('Open this saved chat (a conversation id) instead of the last one'),
        },
        async (args) => {
          try {
            const shot = await lookAtPage(APP_URL, args);
            const errors = shot.errors.length ? `Errors on the page:\n- ${shot.errors.join('\n- ')}` : 'No errors on the page.';
            return {
              content: [
                { type: 'image', data: shot.png, mimeType: 'image/png' },
                { type: 'text', text: `Page title: ${shot.title}\n${errors}` },
              ],
            };
          } catch (e) {
            return { content: [{ type: 'text', text: (e as Error).message }], isError: true };
          }
        },
      ),
    ],
  });

  // 4. After a file change really happened: report it with its "+added −removed" line counts.
  const undo = new TaskUndo(WORKSPACE, UNDO_DIR);
  const linesBefore = new Map<string, number>(); // Write replaces a whole file: remember its old length
  const rememberOldLength: HookCallback = async (input) => {
    if (input.hook_event_name !== 'PreToolUse') return {};
    // For Undo: keep a copy of the file as it is before Claude's first edit to it.
    const edited = editedFile(input.tool_name, (input.tool_input ?? {}) as Record<string, unknown>, WORKSPACE);
    if (edited !== null) undo.remember(pathOf((input.tool_input ?? {}) as Record<string, unknown>)!);
    if (input.tool_name === 'Write') {
      const file = pathOf((input.tool_input ?? {}) as Record<string, unknown>);
      try { linesBefore.set(input.tool_use_id, file ? countLines(readFileSync(path.resolve(WORKSPACE, file), 'utf8')) : 0); }
      catch { linesBefore.set(input.tool_use_id, 0); } // new file
    }
    return {};
  };
  const reportChange: HookCallback = async (input) => {
    if (input.hook_event_name !== 'PostToolUse') return {};
    const toolInput = (input.tool_input ?? {}) as Record<string, unknown>;
    const file = editedFile(input.tool_name, toolInput, WORKSPACE);
    if (file === null) return {};
    const { added, removed } = changeStats(input.tool_name, toolInput, linesBefore.get(input.tool_use_id) ?? 0);
    send({ type: 'file_change', file: path.relative(WORKSPACE, file), added, removed, diff: describe(input.tool_name, toolInput, WORKSPACE).detail });
    // Undo is offered as soon as something changed (so it works even if the task is stopped halfway).
    undo.recordAfter(pathOf(toolInput)!);
    send({ type: 'undo_available', id: undo.id, files: undo.files() });
    return {};
  };

  const run = query({
    prompt: planFirst ? PLAN_FIRST_NOTE + task : task,
    options: {
      model: MODEL,
      cwd: WORKSPACE,
      tools: CODING_TOOLS,                  // the ONLY built-in tools Claude gets (see rules.ts)
      mcpServers: { alice: checklistServer },
      permissionMode: 'default',            // nothing is auto-approved except the allow list below
      allowedTools: ALWAYS_ALLOWED_TOOLS,   // reading, searching, and the checklist
      disallowedTools: SDK_DENY_RULES,      // second safety layer behind the hook
      canUseTool: askUser,
      hooks: {
        PreToolUse: [{ hooks: [safetyHook, rememberOldLength] }],
        PostToolUse: [{ hooks: [reportChange] }],
      },
      settingSources: [],                   // ignore other settings files: only ALICE's rules apply
      maxBudgetUsd: MAX_BUDGET_USD,
      maxTurns: MAX_TURNS,
      abortController: abort,
      systemPrompt: { type: 'preset', preset: 'claude_code', append: INSTRUCTIONS },
      // Continue an earlier task's conversation, so Claude remembers what it did and why.
      resume,
      // Keep ALICE's Claude sessions in their own folder, apart from your personal Claude Code history.
      env: { ...process.env, CLAUDE_CONFIG_DIR: SESSIONS_DIR },
    },
  });

  // Claude's text between steps is "narration" ("Now the worker. It keeps…"). It's held back until
  // the next step starts, because Claude's LAST text is its final report, which goes to ALICE instead.
  let pendingText = '';
  runningTasks.add(undo.id); // no Undo while Claude is still working on these files
  try {
    for await (const message of run) {
      if (message.type === 'assistant') {
        state.started = true;
        for (const block of message.message.content) {
          if (block.type === 'text' && block.text.trim()) {
            pendingText += (pendingText ? '\n\n' : '') + block.text.trim();
          } else if (block.type === 'tool_use') {
            if (pendingText) {
              send({ type: 'narration', text: pendingText });
              pendingText = '';
            }
            // Show what Claude is doing ("Read chat.ts", "Running: npm test"); the checklist shows itself.
            if (block.name !== CHECKLIST_TOOL && block.name !== PLAN_TOOL) // the plan shows itself as a card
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
          sessionId: message.session_id, // ALICE stores this, to continue next time
        });
      }
    }
  } finally {
    runningTasks.delete(undo.id);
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
    const feedback = typeof body.feedback === 'string' ? body.feedback.trim().slice(0, 4000) : '';
    entry.resolve({
      decision: body.approve !== true ? 'deny' : body.allEditsToFile === true ? 'approve_file' : 'approve',
      feedback: feedback || undefined,
    });
    res.writeHead(204).end();
    return;
  }

  // Undo a finished task's file changes → { restored, removed, skipped }, or 404 if unknown / already undone.
  const undoMatch = req.url?.match(/^\/undo\/([0-9a-f-]{36})$/);
  if (req.method === 'POST' && undoMatch) {
    if (runningTasks.has(undoMatch[1])) { res.writeHead(409).end('That task is still running. Stop it first.'); return; }
    try {
      const result = undoTask(undoMatch[1], WORKSPACE, UNDO_DIR);
      if (!result) { res.writeHead(404).end(); return; }
      res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify(result));
    } catch (err) {
      res.writeHead(500).end(err instanceof Error ? err.message : String(err));
    }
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

    const planFirst = body.planFirst === true;
    const resume = typeof body.resume === 'string' && /^[0-9a-f-]{36}$/i.test(body.resume) ? body.resume : undefined;
    const state = { started: false };
    try {
      send({ type: 'progress', text: resume
        ? `Claude (${MODEL}) is continuing its previous session in this chat.`
        : `Claude (${MODEL}) started on the ALICE folder.` });
      try {
        await runTask(task, send, abort, resume, state, planFirst);
      } catch (err) {
        // The old session couldn't be loaded (e.g. its files were deleted). Start fresh — but only if
        // nothing has happened yet, so no step is ever done twice.
        if (!resume || state.started || abort.signal.aborted) throw err;
        send({ type: 'progress', text: "Couldn't continue the previous session, so Claude is starting fresh." });
        await runTask(task, send, abort, undefined, state, planFirst);
      }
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
