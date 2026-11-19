import { AgentEvent, Approval, ChatMessage, StreamEvent, WorkItem } from '../interfaces/interfaces';

// Turns Claude's events into what the chat shows. Plain functions (no Angular), so they're easy to test,
// and the same code is used for live events AND for reopened chats (which replay the saved events).

const AGENT_EVENTS = new Set(['progress', 'narration', 'checklist', 'file_change', 'approval', 'approval_done']);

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
      const approval: Approval = { id: event.id, title: event.title, detail: event.detail, file: event.file, state: 'waiting' };
      return { ...msg, work: [...work, { kind: 'approval', approval }] };
    }
    case 'approval_done':
      return withApprovalState(msg, event.id, !event.approved ? 'denied' : event.allFile ? 'approved_file' : 'approved');
  }
}

// Changes one card's state (Approve / Deny clicked, or the server reported the answer).
export function withApprovalState(msg: ChatMessage, id: string, state: Approval['state']): ChatMessage {
  if (!msg.work?.some((w) => w.kind === 'approval' && w.approval.id === id)) return msg;
  return {
    ...msg,
    work: msg.work.map((w) => (w.kind === 'approval' && w.approval.id === id ? { kind: 'approval', approval: { ...w.approval, state } } : w)),
  };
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
