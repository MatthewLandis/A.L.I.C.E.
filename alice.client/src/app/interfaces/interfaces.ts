export interface ChatResponse {
  conversationId: number | null; // null for temporary chats
  reply: string;
  imageUrl: string | null; // set when ALICE created an image
}

// Who a chat is with: ALICE, DEWEY (her organizer, on his own model), or Claude directly (the coding agent).
export type Agent = 'alice' | 'dewey' | 'claude';

export interface ChatMessage {
  id?: number;                 // the saved message's id: yours for Edit / Regenerate, hers for 👍 / ✏️ (not set in temporary chats)
  role: 'user' | Agent;        // 'dewey' = a reply from DEWEY
  ownModel?: boolean;          // her own model wrote this reply (only those can be 👍'd)
  voice?: VoiceMark;           // your 👍 / ✏️ on this reply, for training her voice
  text: string;
  time: Date;
  imageUrl?: string | null;    // ? = optional: only some messages have an image
  attachments?: AttachmentView[]; // files you attached (only on your messages)
  work?: WorkItem[];           // everything Claude showed while working, in order (see agent-work.ts)
  checklist?: ChecklistItem[]; // Claude's plan: ✔ completed, ◌ in_progress, ○ pending
  undo?: UndoState;            // set when Claude changed files: the Undo button under the reply
  secondOpinion?: SecondOpinion; // Claude's "Claude adds…" card (when Claude added something or disagreed)
  tools?: ToolUse[];           // every tool ALICE used for this reply, in order (the tool trace)
  findings?: Finding[];        // D.E.W.E.Y.'s inspection cards (🧹 Inspect)
}

// One thing D.E.W.E.Y.'s inspection found: a card with Approve / Skip. Nothing changes until you approve.
export interface Finding {
  id: string;
  kind: 'duplicate_facts' | 'similar_facts' | 'unanswered_chats' | 'duplicate_titles' | 'untitled_chats'
    | 'unused_models' | 'old_training_files' | 'conflicting_facts' | 'stale_facts' | 'unfinished_tasks' | 'journal_questions';
  action: 'delete_facts' | 'merge_facts' | 'delete_chats' | 'rename_chats' | 'check_removed'
    | 'resolve_conflict' | 'review_fact' | 'open_chat' | 'note';
  title: string;
  detail: string;
  items: FindingItem[];
  suggestion?: string | null;      // merge cards: the combined fact (you can edit it first)
  state: 'open' | 'done' | 'skipped';
  result?: string | null;          // what happened when you approved it
  command?: string | null;         // disk cards: the commands for YOU to run (he never deletes files himself)
  error?: string;                  // shown on the card when approving failed (not saved)
  working?: boolean;               // waiting for the server
}

// A fact or chat on a card: its id, its text (or title), and its new title for renames.
export interface FindingItem {
  id: number;
  text: string;
  newText?: string | null;
  size?: string | null;    // disk items: how big it is, e.g. "5.0 GB"
}

// Your mark on one of her replies (stage 2 training): 👍 "sounds like her", or ✏️ how she should have said it.
export interface VoiceMark {
  kind: 'approved' | 'rewritten';
  text?: string | null; // your rewrite (only for 'rewritten')
}

// From /api/voice: how many of her replies you've marked so far.
export interface VoiceCounts {
  approved: number;
  rewritten: number;
}

// One tool ALICE used, e.g. { tool: 'read_file', label: 'Read file', detail: 'ALICE.Server/Identity/ALICE.md' }.
export interface ToolUse {
  tool: string;
  label: string;
  detail?: string | null;
}

// Claude's second opinion: off (default), auto (ALICE asks Claude when it matters), or always.
export type SecondOpinionMode = 'off' | 'auto' | 'always';

// One thing Claude flagged in ALICE's answer.
export interface SecondOpinionPoint {
  claim: string;
  issue: string;
  severity: 'high' | 'medium' | 'low';
  howToCheck: string;
}

// The "Claude adds…" card under a reply.
export interface SecondOpinion {
  verdict: 'adds' | 'disagree';
  note: string;
  points: SecondOpinionPoint[];
}

// One file a Claude task changed (what Undo would put back).
export interface UndoFile {
  file: string;
  change: 'edited' | 'created' | 'deleted';
  canUndo: boolean; // false for files too big to keep a copy of
}

// The Undo button's state: available → confirm (are you sure?) → working → done. 'gone' = can't be undone anymore.
export interface UndoState {
  id: string;
  files: UndoFile[];
  state: 'available' | 'confirm' | 'working' | 'done' | 'gone';
  error?: string;
}

// What the server answers after an Undo.
export interface UndoResult {
  restored: string[];
  removed: string[];
  skipped: { file: string; reason: string }[];
  note: string; // the "↩ …undone…" line added to the end of the reply
}

// An attachment shown in the chat. url: a "data:" URL right after sending, or /api/attachments/{id} later.
export interface AttachmentView {
  name: string;
  contentType: string;
  url: string;
}

// A file you've added but not sent yet (shown as a preview above the message box).
export interface PendingAttachment {
  name: string;
  contentType: string;
  base64: string;   // the file's bytes as text, the way JSON can carry them
  dataUrl: string;  // "data:image/png;base64,…" — used for the preview and the sent message
}

// One thing in Claude's work timeline.
export type WorkItem =
  | { kind: 'narration'; text: string }   // Claude explaining what it's about to do
  | { kind: 'step'; text: string }        // a tool use, e.g. "Read chat.css", "Running: npm test"
  | { kind: 'file_change'; file: string; added: number; removed: number; diff: string } // an edit that happened
  | { kind: 'approval'; approval: Approval }; // an Approve/Deny card

// One line of Claude's checklist.
export interface ChecklistItem {
  text: string;
  status: 'pending' | 'in_progress' | 'completed';
}

// One Approve/Deny card: Claude (or ALICE) asking before it does something.
export interface Approval {
  id: string;
  title: string;   // e.g. "Edit alice.client\src\app\chat\chat.ts"
  detail: string;  // e.g. the change: "- old line\n+ new line"
  file?: string | null; // set only for file edits: then "Approve all edits to this file" is offered
  kind?: 'plan';        // Claude's plan (plan-first tasks): detail is Markdown, and you can suggest changes
  state: 'waiting' | 'approved' | 'approved_file' | 'denied' | 'feedback'; // feedback = you asked for plan changes
  feedback?: string;    // what you asked to change
}

// What the browser sends to /api/chat/stream.
export interface ChatRequest {
  conversationId: number | null;
  message: string;
  requestId: string;   // random Id: if the same request arrives twice, the server answers it only once
  temporary: boolean;  // true = nothing is saved and memory can't change
  history?: { role: ChatMessage['role']; text: string }[]; // only for temporary chats
  agent?: Agent; // who a NEW chat is with (the server ignores it for existing chats)
  planFirst?: boolean; // chats with Claude: Claude shows a plan to approve before changing anything
  inspect?: boolean;   // chats with D.E.W.E.Y.: run his inspection (🧹 Inspect)
  attachments?: { name: string; contentType: string; base64: string }[];
  answerAgainFrom?: number; // Edit / Regenerate: answer this saved message again (everything after it is removed)
  secondOpinion?: SecondOpinionMode; // Claude's second opinion (the server treats a missing value as 'off')
}

// One event from /api/chat/stream.
export type StreamEvent =
  | { type: 'delta'; text: string } // the next piece of ALICE's reply
  | { type: 'done'; conversationId: number | null; reply: string; imageUrl: string | null; userMessageId?: number | null;
      aliceMessageId?: number | null; ownModel?: boolean } // finished
  | { type: 'error'; message: string }
  // while Claude works on a task:
  | AgentEvent;

// Events while Claude works on a task (live, and saved with the reply for reopened chats).
export type AgentEvent =
  | { type: 'progress'; text: string }
  | { type: 'narration'; text: string }
  | { type: 'checklist'; items: ChecklistItem[] }
  | { type: 'file_change'; file: string; added: number; removed: number; diff: string }
  | { type: 'approval'; id: string; title: string; detail: string; file?: string | null; kind?: 'plan' }
  | { type: 'approval_done'; id: string; approved: boolean; allFile?: boolean; feedback?: string }
  | { type: 'undo_available'; id: string; files: UndoFile[] } // Claude changed files: Undo is possible
  | { type: 'undone'; id: string }                            // saved after you clicked Undo
  | ({ type: 'second_opinion' } & SecondOpinion)              // Claude added something to ALICE's answer, or disagreed
  | ({ type: 'tool_use' } & ToolUse)                          // ALICE used a tool (web search, memory, files…)
  | ({ type: 'finding' } & Finding);                          // D.E.W.E.Y.'s inspection found something

// One past chat, for the "past chats" list.
export interface ConversationInfo {
  id: number;
  title: string;
  createdAt: string; // dates arrive from the server as text, e.g. "2026-11-16T23:44:32Z"
  updatedAt?: string; // when its newest message was written (the list is sorted by this)
  snippet?: string | null; // while searching: the matching bit of a message
  agent?: Agent; // who the chat is with
}

// A saved message, as the server sends it when reopening a chat.
export interface StoredMessage {
  id?: number;
  role: 'user' | Agent;
  text: string;
  createdAt: string;
  imageUrl: string | null;
  agentLog?: AgentEvent[] | null; // Claude's work events for this reply, if Claude was used
  attachments?: AttachmentView[];  // files you attached to this message
  ownModel?: boolean;              // her own model wrote this reply
  voice?: VoiceMark | null;        // your 👍 / ✏️ on this reply
}

// One fact on the Memory page.
export interface MemoryInfo {
  id: number;
  fact: string;
  createdAt: string;
  sourceConversationId: number | null; // the chat this fact came from (null if unknown)
  sourceConversationTitle: string | null;
}

// Totals from /api/usage.
export interface UsageTotals {
  replies: number;
  inputTokens: number;
  cachedTokens: number;
  outputTokens: number;
  costUsd: number | null; // null until prices are set in appsettings.json
  repliesWithoutCost: number;
}

// One journal entry from /api/journal: what ALICE wrote about one day, after it ended.
export interface JournalEntry {
  day: string; // "2026-11-20"
  text: string; // markdown: What happened / About the user / How I did / Questions I have
  messageCount: number; // how many of your messages she read
  createdAt: string;
  disagreements: Disagreement[];
}

// One disagreement she found that day, and how it ended.
export interface Disagreement {
  id: number;
  day: string;
  with: 'user' | 'claude';
  topic: string;
  herPosition: string;
  theirPosition: string;
  outcome: DisagreementOutcome;
  why: string;
}

export type DisagreementOutcome =
  | 'fact_corrected'
  | 'she_changed_mind'
  | 'she_gave_in'
  | 'they_changed_mind'
  | 'still_disagree'
  | 'she_ignored';

// From /api/journal/disagreements?days=N: how often each outcome happened.
export interface DisagreementSummary {
  from: string;
  to: string;
  total: number;
  byOutcome: Record<DisagreementOutcome, number>;
  items: Disagreement[];
}

// One weekly reflection from /api/reflections: what ALICE made of a week, and whether she changed self.md.
export interface Reflection {
  id: number;
  weekStart: string; // "2026-11-16" (a Monday)
  weekEnd: string; // "2026-11-22" (a Sunday)
  text: string; // markdown: What I noticed / What worked / Disagreements / Decision
  changed: boolean; // did she change self.md?
  reason: string; // why she changed it (or why her change was refused)
  entryCount: number; // journal entries she read
  createdAt: string;
  previousVersionId: number | null; // roll back to this to undo her change
  before: string | null; // self.md before her change
  after: string | null; // self.md after it
  isCurrent: boolean; // her change is still what self.md says
}
