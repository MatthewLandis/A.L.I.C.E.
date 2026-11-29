// The browser remembers which chat you were in under this name, so a reload can reopen it.
// The Memory and Journal pages use it too: clicking a chat there saves it, and the chat page opens it.
// localStorage = a small key/value store in the browser that survives reloads.
// try/catch because some browsers (private mode, blocked storage) throw when it's used.
const SAVED_CHAT_KEY = 'alice.conversationId';

export function readSavedChat(): number | null {
  try {
    const value = localStorage.getItem(SAVED_CHAT_KEY);
    return value ? Number(value) : null;
  } catch {
    return null;
  }
}

// null = no chat: the chat page starts with a new one.
export function saveChat(id: number | null) {
  try {
    if (id === null) localStorage.removeItem(SAVED_CHAT_KEY);
    else localStorage.setItem(SAVED_CHAT_KEY, String(id));
  } catch {
    // storage not available: the app still works, it just won't reopen the chat after a reload
  }
}
