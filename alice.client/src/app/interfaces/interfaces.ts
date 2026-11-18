export interface ChatResponse {
  conversationId: number | null; // null for temporary chats
  reply: string;
  imageUrl: string | null; // set when ALICE created an image
}

export interface ChatMessage {
  role: 'user' | 'alice';
  text: string;
  time: Date;
  imageUrl?: string | null; // ? = optional: only some messages have an image
  activity?: string[];      // what Claude did while working ("Reading chat.ts", "Running: npm test")
  approvals?: Approval[];   // cards waiting for (or answered with) Approve / Deny
}

// One Approve/Deny card: Claude (or ALICE) asking before it does something.
export interface Approval {
  id: string;
  title: string;   // e.g. "Edit alice.client\src\app\chat\chat.ts"
  detail: string;  // e.g. the change: "- old line\n+ new line"
  state: 'waiting' | 'approved' | 'denied';
}

// What the browser sends to /api/chat/stream.
export interface ChatRequest {
  conversationId: number | null;
  message: string;
  requestId: string;   // random Id: if the same request arrives twice, the server answers it only once
  temporary: boolean;  // true = nothing is saved and memory can't change
  history?: { role: 'user' | 'alice'; text: string }[]; // only for temporary chats
}

// One event from /api/chat/stream.
export type StreamEvent =
  | { type: 'delta'; text: string } // the next piece of ALICE's reply
  | { type: 'done'; conversationId: number | null; reply: string; imageUrl: string | null } // finished
  | { type: 'error'; message: string }
  // while Claude works on a task:
  | { type: 'progress'; text: string }
  | { type: 'approval'; id: string; title: string; detail: string }
  | { type: 'approval_done'; id: string; approved: boolean };

// One past chat, for the "past chats" list.
export interface ConversationInfo {
  id: number;
  title: string;
  createdAt: string; // dates arrive from the server as text, e.g. "2026-11-16T23:44:32Z"
}

// A saved message, as the server sends it when reopening a chat.
export interface StoredMessage {
  role: 'user' | 'alice';
  text: string;
  createdAt: string;
  imageUrl: string | null;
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
