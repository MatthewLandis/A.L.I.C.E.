import { AgentEvent, Approval, ChatMessage, StreamEvent, ToolUse, UndoFile, WorkItem } from '../interfaces/interfaces';

// Turns Claude's events into what the chat shows. Plain functions (no Angular), so they're easy to test,
// and the same code is used for live events AND for reopened chats (which replay the saved events).

const AGENT_EVENTS = new Set(['progress', 'narration', 'checklist', 'file_change', 'approval', 'approval_done', 'undo_available', 'undone', 'second_opinion', 'tool_use', 'finding']);

export function isAgentEvent(event: StreamEvent): event is AgentEvent {
  return AGENT_EVENTS.has(event.type);
}

// Returns the message with one Claude event added (never changes the original — signals need new objects).
export function applyAgentEvent(msg: ChatMessage, event: AgentEvent): ChatMessage {
  const work = msg.work ?? [];
  switch (event.type) {
    case 'progress':
      return { ...msg, work: [...work, { kind: 'step', text: event.text }] };
    case 'narration':
      return { ...msg, work: [...work, { kind: 'narration', text: event.text }] };
    case 'file_change':
      return { ...msg, work: [...work, { kind: 'file_change', file: event.file, added: event.added, removed: event.removed, diff: event.diff }] };
    case 'checklist':
      return { ...msg, checklist: event.items }; // Claude always sends the whole list
    case 'approval': {
      const approval: Approval = { id: event.id, title: event.title, detail: event.detail, file: event.file, kind: event.kind, state: 'waiting' };
      return { ...msg, work: [...work, { kind: 'approval', approval }] };
    }
    case 'approval_done':
      if (event.feedback) return withApprovalState(msg, event.id, 'feedback', event.feedback);
      return withApprovalState(msg, event.id, !event.approved ? 'denied' : event.allFile ? 'approved_file' : 'approved');
    case 'undo_available':
      // Sent after every file change, with the whole list so far: the newest one counts.
      return { ...msg, undo: { id: event.id, files: event.files, state: 'available' } };
    case 'undone':
      return msg.undo?.id === event.id ? { ...msg, undo: { ...msg.undo, state: 'done' } } : msg;
    case 'second_opinion':
      return { ...msg, secondOpinion: { verdict: event.verdict, note: event.note, points: event.points ?? [] } };
    case 'tool_use':
      return { ...msg, tools: [...(msg.tools ?? []), { tool: event.tool, label: event.label, detail: event.detail }] };
    case 'finding': {
      // D.E.W.E.Y.'s card (as found, or as answered in a reopened chat).
      const { type, ...finding } = event;
      return { ...msg, findings: [...(msg.findings ?? []).filter((f) => f.id !== finding.id), finding] };
    }
  }
}

// The one-line tool trace: "Web search ×2 · Read file ×3 · Second opinion" (in the order first used).
export function toolSummary(tools: ToolUse[] | undefined): string {
  const counts = new Map<string, number>();
  for (const t of tools ?? []) counts.set(t.label, (counts.get(t.label) ?? 0) + 1);
  return [...counts].map(([label, n]) => (n > 1 ? `${label} ×${n}` : label)).join(' · ');
}

// Changes one card's state (Approve / Deny clicked, or the server reported the answer).
// feedback: what you asked to change on a plan card.
export function withApprovalState(msg: ChatMessage, id: string, state: Approval['state'], feedback?: string): ChatMessage {
  if (!msg.work?.some((w) => w.kind === 'approval' && w.approval.id === id)) return msg;
  return {
    ...msg,
    work: msg.work.map((w) =>
      w.kind === 'approval' && w.approval.id === id ? { kind: 'approval', approval: { ...w.approval, state, feedback } } : w),
  };
}

// For the "are you sure?" line: "This puts back chat.css and chat.html and removes new.ts (Claude created it)."
export function undoDescription(files: UndoFile[]): string {
  const list = (names: string[]) => (names.length <= 1 ? names.join('') : `${names.slice(0, -1).join(', ')} and ${names.at(-1)}`);
  const back = files.filter((f) => f.canUndo && f.change !== 'created').map((f) => f.file);
  const remove = files.filter((f) => f.canUndo && f.change === 'created').map((f) => f.file);
  const parts: string[] = [];
  if (back.length) parts.push(`puts back ${list(back)} as ${back.length === 1 ? 'it was' : 'they were'}`);
  if (remove.length) parts.push(`removes ${list(remove)} (Claude created ${remove.length === 1 ? 'it' : 'them'})`);
  return parts.length ? `This ${parts.join(' and ')}.` : 'There is nothing Undo can put back.';
}

// For display: back-to-back file changes become ONE group, like "Edited 2 files +21 −1".
export type WorkGroup =
  | Exclude<WorkItem, { kind: 'file_change' }>
  | { kind: 'changes'; files: string[]; added: number; removed: number; changes: Extract<WorkItem, { kind: 'file_change' }>[] };

export function groupWork(work: WorkItem[] | undefined): WorkGroup[] {
  const groups: WorkGroup[] = [];
  for (const item of work ?? []) {
    const last = groups.at(-1);
    if (item.kind !== 'file_change') {
      groups.push(item);
    } else if (last?.kind === 'changes') {
      last.changes.push(item);
      last.added += item.added;
      last.removed += item.removed;
      if (!last.files.includes(item.file)) last.files.push(item.file);
    } else {
      groups.push({ kind: 'changes', files: [item.file], added: item.added, removed: item.removed, changes: [item] });
    }
  }
  return groups;
}
