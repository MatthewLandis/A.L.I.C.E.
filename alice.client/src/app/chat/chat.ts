import { Component, DestroyRef, ElementRef, computed, inject, signal, viewChild } from '@angular/core';
import { DatePipe } from '@angular/common'; // step 1: bring DatePipe into this file
import { FormsModule } from '@angular/forms'; // gives <form> the (ngSubmit) event, which stops the page reload
import { Subject, Subscription, debounceTime, defer, finalize, retry, switchMap } from 'rxjs';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ChatService } from './chat.service';
import { MarkdownPipe } from './markdown.pipe';
import { CopyButtons, copyText } from './copy-buttons';
import { Sidebar, isWideScreen } from './sidebar';
import { readSavedChat, saveChat } from './saved-chat';
import { ImageViewer, ViewedImage } from './image-viewer';
import { applyAgentEvent, groupWork, isAgentEvent, toolSummary, undoDescription, withApprovalState } from './agent-work';
import { ACCEPTED_FILES, readFile, rejectReason } from './attachments';
import { Agent, Approval, ChatMessage, ChatRequest, Finding, ConversationInfo, PendingAttachment, StreamEvent, UndoState, VoiceMark } from '../interfaces/interfaces';

// Who A.L.I.C.E. greets on the start screen.
const USER_NAME = 'Matthew';

// How long the fade out takes when the chat on screen changes (another agent, another chat...), in milliseconds
// (the fade back in takes as long).
// Keep it the same as the transition on .stage in chat.css.
export const FADE_MS = 200;

@Component({
  selector: 'app-chat',
  imports: [DatePipe, FormsModule, MarkdownPipe, CopyButtons, Sidebar, ImageViewer], // step 2: hands them to the HTML
  templateUrl: './chat.html',
  styleUrls: ['./chat.css', './cards.css'],
  // Coming back to the page: check the time again, so it doesn't still say "Good morning" in the evening.
  host: { '(window:focus)': 'hour.set(currentHour())' },
})
export class Chat {
  private readonly chat = inject(ChatService); //connects to ChatService

  readonly messages = signal<ChatMessage[]>([]);
  readonly draft = signal('');
  // The message box itself (#messageBox in chat.html), so send() can empty it directly. See send().
  private readonly messageBox = viewChild<ElementRef<HTMLTextAreaElement>>('messageBox');
  readonly sending = signal(false);
  readonly conversationId = signal<number | null>(null); // set by the server after the first message
  readonly conversations = signal<ConversationInfo[]>([]); // past chats, newest first
  readonly temporary = signal(false); // true = nothing is saved, memory can't change
  readonly agent = signal<Agent>('alice'); // who this chat is with (the ALICE | DEWEY | Claude buttons)

  // The big greeting on the start screen: each agent has its own (see greetingFor at the bottom).
  readonly currentHour = () => new Date().getHours();
  readonly hour = signal(this.currentHour());
  readonly greeting = computed(() => greetingFor(this.agent(), this.hour()));
  readonly about = computed(() => ABOUT[this.agent()]); // and, under the message box, who they are

  readonly pending = signal<PendingAttachment[]>([]); // files added but not sent yet
  readonly attachError = signal('');                  // e.g. "too big"
  readonly acceptedFiles = ACCEPTED_FILES;            // for the file picker

  // ---- Full-screen image viewer (click an image) ----
  readonly viewing = signal<ViewedImage | null>(null); // the image open right now (null = none)

  // name: the file name Save uses. ALICE's images come from /api/images/12 → "alice-image-12.webp".
  viewImage(url: string, name?: string) {
    this.viewing.set({ url, name: name ?? `alice-image-${url.split('/').pop()}.webp` });
  }

  // ---- The "Thinking… 12s" timer ----
  private readonly startedAt = signal<number | null>(null); // when you pressed Send (null = not waiting)
  private readonly now = signal(Date.now());                // updated every second while waiting
  private ticker?: ReturnType<typeof setInterval>;
  private current?: Subscription; // the reply in progress (Stop cancels it)
  // computed(...) recalculates by itself whenever startedAt or now changes, so the text updates every second.
  readonly elapsed = computed(() => {
    const start = this.startedAt();
    return start === null ? '' : formatElapsed(this.now() - start);
  });

  // Runs once when the page opens: load the past-chats list, and reopen the last chat if there was one.
  constructor() {
    inject(DestroyRef).onDestroy(() => { // stop the timers if the page goes away
      clearInterval(this.ticker);
      clearTimeout(this.fadeTimer);
    });
    // Load all three pictures now, so the first switch doesn't fade in without one.
    for (const agent of Object.keys(ABOUT)) new Image().src = `/images/${agent}.webp`;
    this.loadConversations();
    this.loadDeweyWaiting();
    // Search: switchMap drops an older search's answer if you've typed more since.
    this.searches
      .pipe(debounceTime(250), switchMap((query) => this.chat.getConversations(query)), takeUntilDestroyed())
      .subscribe({ next: (list) => this.conversations.set(list), error: (err) => console.log(err) });
    const savedId = readSavedChat();
    if (savedId !== null) this.openChat(savedId);
  }

  send() {
    const text = this.draft().trim();
    const files = this.pending();
    if ((!text && files.length === 0) || this.sending()) return; // need some text or an attachment
    this.finishFade(); // sent during the fade: it goes to the agent or chat you just picked

    const temporary = this.temporary();
    const isNewChat = this.conversationId() === null && !temporary;
    // Temporary chats aren't stored on the server, so the browser sends the chat so far.
    const history = temporary ? this.messages().map(({ role, text }) => ({ role, text })) : undefined;
    // One Id per message. If the connection drops and we try again, the server sees the same Id
    // and won't process (or save) the message twice.
    const requestId = crypto.randomUUID();

    this.addMessage('user', text);
    if (files.length > 0) {
      // Show the attachments in your message right away (from memory; after a reload they come from the server).
      const views = files.map(({ name, contentType, dataUrl }) => ({ name, contentType, url: dataUrl }));
      this.updateMessage(this.messages().length - 1, { attachments: views });
    }
    const attachments = files.map(({ name, contentType, base64 }) => ({ name, contentType, base64 }));
    this.pending.set([]);
    this.attachError.set('');
    this.draft.set('');
    // Also empty the box on screen ourselves. Angular updates the page a moment after each event, so if
    // Enter comes right after the last keystroke, the box never showed draft = "your text" to Angular:
    // it still thinks the box says "", sees "" again, and leaves your old text sitting in the box.
    const box = this.messageBox()?.nativeElement;
    if (box) box.value = '';
    this.streamReply({
      conversationId: temporary ? null : this.conversationId(),
      message: text, requestId, temporary, history,
      attachments: attachments.length > 0 ? attachments : undefined,
      agent: this.agent(),
      claudeSession: this.temporaryClaudeSession(),
    }, isNewChat);
  }

  // Temporary chats with Claude: nothing is saved on the server, so the browser keeps Claude's session and
  // sends it back with the next message (Claude then remembers the conversation). Cleared with each new chat.
  private readonly claudeSession = signal<string | null>(null);
  private temporaryClaudeSession(): string | undefined {
    return this.temporary() && this.agent() === 'claude' ? this.claudeSession() ?? undefined : undefined;
  }

  // Approve or Skip one of his cards. Skip also means "not a problem, don't show this again".
  // text: the fact as you edited it. choice: which button, on cards with several.
  answerFinding(index: number, finding: Finding, approve: boolean, text?: string, choice?: string) {
    const msg = this.messages()[index];
    if (msg?.id === undefined || finding.state !== 'open' || finding.working) return;
    this.setFinding(index, { ...finding, working: true, error: undefined });
    this.chat.answerFinding(msg.id, finding.id, approve, text, choice).subscribe({
      next: (now) => {
        this.setFinding(index, now);
        this.loadDeweyWaiting(); // one fewer card waiting
      },
      error: (err) => this.setFinding(index, {
        ...finding, working: false,
        error: typeof err?.error === 'string' ? err.error : "Couldn't do that. Please try again.",
      }),
    });
  }

  // "Open chat" on a reminder card (e.g. a Claude task that stopped): shows that chat.
  openFromCard(conversationId: number) {
    if (this.sending()) return;
    this.openChat(conversationId, true);
  }

  // The marker on the D.E.W.E.Y. button: cards in his latest daily report that wait for an answer.
  readonly deweyWaiting = signal(0);
  loadDeweyWaiting() {
    this.chat.getDeweyWaiting().subscribe({
      next: ({ waiting }) => this.deweyWaiting.set(waiting),
      error: (err) => console.log(err), // the marker just stays as it was
    });
  }

  // Disk cards: copy their commands, to paste into your terminal.
  readonly copiedCommand = signal<string | null>(null);
  copyCommand(finding: Finding) {
    if (!finding.command) return;
    copyText(finding.command).then((ok) => {
      if (!ok) return;
      this.copiedCommand.set(finding.id);
      setTimeout(() => this.copiedCommand.set(null), 1500);
    });
  }

  private setFinding(index: number, finding: Finding) {
    const msg = this.messages()[index];
    this.updateMessage(index, { findings: msg.findings?.map((f) => (f.id === finding.id ? finding : f)) });
  }

  // Adds ALICE's (empty) reply at the end and fills it in as the server streams her answer.
  // Used by send() and by Edit / Regenerate.
  private streamReply(request: ChatRequest, isNewChat: boolean) {
    this.opening?.unsubscribe(); // a chat still loading must not replace this one while the reply comes in
    this.sending.set(true);
    this.startTimer();
    const agent = this.agent();
    this.addMessage(agent, ''); // an empty reply that fills in as the words arrive (hers or DEWEY's)
    const index = this.messages().length - 1;

    // defer(...) builds the request fresh each time it's (re)tried; retry once after 1 second.
    // The subscription is kept so Stop can cancel it.
    this.current = defer(() => {
      this.updateMessage(index, { text: '' }); // start the reply over on a retry
      return this.chat.stream(request);
    })
      .pipe(
        retry({ count: 1, delay: 1000 }),
        finalize(() => {                          // runs once at the end, success or failure
          this.sending.set(false);
          this.stopTimer();
        }),
      )
      .subscribe({
        next: (event) => this.handleEvent(event, index, isNewChat),
        error: (err) => {
          console.log(err);
          this.updateMessage(index, { text: `Sorry, I could not reach ${agentName(agent)}. Please try again.` });
        },
      });
  }

  private startTimer() {
    clearInterval(this.ticker);
    this.startedAt.set(Date.now());
    this.now.set(Date.now());
    this.ticker = setInterval(() => this.now.set(Date.now()), 1000); // tick once a second
  }

  private stopTimer() {
    clearInterval(this.ticker);
    this.startedAt.set(null);
  }

  // ---- Attachments: 📎 button, paste (Ctrl+V), or drag and drop ----

  // Reads the files and adds them to the previews above the message box (or says why one can't be added).
  async addFiles(files: File[]) {
    this.attachError.set('');
    for (const file of files) {
      const problem = rejectReason(file, this.pending().length);
      if (problem) {
        this.attachError.set(problem);
        continue;
      }
      const attachment = await readFile(file);
      this.pending.update((list) => [...list, attachment]);
    }
  }

  removeAttachment(index: number) {
    this.pending.update((list) => list.filter((_, i) => i !== index));
  }

  // The 📎 button's file picker.
  onFilesPicked(input: HTMLInputElement) {
    void this.addFiles(Array.from(input.files ?? []));
    input.value = ''; // so picking the same file again still works
  }

  // Ctrl+V in the message box: if the clipboard holds a file (e.g. a screenshot), attach it.
  // Plain text pastes normally.
  onPaste(event: ClipboardEvent) {
    const files = Array.from(event.clipboardData?.files ?? []);
    if (files.length === 0) return;
    event.preventDefault();
    void this.addFiles(files);
  }

  // Files dropped anywhere on the page.
  onDrop(event: DragEvent) {
    event.preventDefault(); // otherwise the browser opens the file itself
    void this.addFiles(Array.from(event.dataTransfer?.files ?? []));
  }

  // Stop button (or Esc): cancel the reply that's in progress.
  // Unsubscribing closes the connection; the server notices and stops OpenAI and any Claude task.
  // Whatever ALICE had written stays, marked "(stopped)".
  stop() {
    if (!this.sending()) return;
    this.current?.unsubscribe(); // also runs finalize(): sending → false, timer stops
    const index = this.messages().length - 1;
    this.messages.update((list) => list.map((m, i) => (i === index ? stoppedMessage(m) : m)));
  }

  // Keys pressed in the message box. Enter sends; Shift+Enter is left alone, so the box adds a new line.
  // Esc stops a reply in progress. isComposing = still typing a character with an IME (e.g. Japanese).
  onKeydown(event: KeyboardEvent) {
    if (event.key === 'Escape' && this.sending()) {
      this.stop();
      return;
    }
    if (event.key !== 'Enter' || event.shiftKey || event.isComposing) return;
    event.preventDefault(); // stop the box from adding a new line
    this.send();
  }

  private handleEvent(event: StreamEvent, index: number, isNewChat: boolean) {
    if (event.type === 'delta') {
      // Add the new piece to the end of her reply.
      this.messages.update((list) => list.map((m, i) => (i === index ? { ...m, text: m.text + event.text } : m)));
    } else if (event.type === 'done') {
      this.updateMessage(index, {
        text: event.reply, imageUrl: event.imageUrl,
        id: event.aliceMessageId ?? undefined, ownModel: event.ownModel ?? false, // for 👍 / ✏️
      });
      // Your message's saved id (needed to edit it later); it's right before ALICE's reply.
      if (event.userMessageId != null) this.updateMessage(index - 1, { id: event.userMessageId });
      if (event.claudeSession) this.claudeSession.set(event.claudeSession); // temporary chats with Claude
      if (event.conversationId !== null) {
        this.conversationId.set(event.conversationId);
        saveChat(event.conversationId);
        if (isNewChat) this.loadConversations(); // a new chat now exists: refresh the list
      }
    } else if (isAgentEvent(event)) {
      // Claude's work: narration, steps, file changes, checklist, approval cards (see agent-work.ts).
      this.messages.update((list) => list.map((m, i) => (i === index ? applyAgentEvent(m, event) : m)));
    } else {
      this.updateMessage(index, { text: 'Error: ' + event.message });
    }
  }

  // You clicked Approve, "Approve all edits to this file", or Deny on a card.
  // feedback: on a plan card, the changes you typed ("Suggest changes"): Claude revises its plan with them.
  answer(approval: Approval, approve: boolean, allEditsToFile = false, feedback?: string) {
    const changes = feedback?.trim() || undefined;
    const state = changes ? 'feedback' : !approve ? 'denied' : allEditsToFile ? 'approved_file' : 'approved';
    this.setApprovalState(approval.id, state, changes); // update right away
    this.chat.answerApproval(approval.id, approve, allEditsToFile, changes).subscribe({
      error: (err) => {
        console.log(err); // e.g. it timed out already
        this.setApprovalState(approval.id, 'denied');
      },
    });
  }

  // Finds the card with this id (in whichever message has it) and changes its state.
  private setApprovalState(id: string, state: Approval['state'], feedback?: string) {
    this.messages.update((list) => list.map((m) => withApprovalState(m, id, state, feedback)));
  }

  // For the HTML: Claude's work with back-to-back file changes grouped ("Edited 2 files +21 −1").
  readonly groupWork = groupWork;
  readonly undoDescription = undoDescription;
  readonly toolSummary = toolSummary;

  // ---- Copy, Edit, Regenerate ----

  readonly editing = signal<number | null>(null); // which of your messages is open for editing
  readonly editDraft = signal('');
  readonly copied = signal<number | null>(null);  // which reply just showed "Copied ✓"

  // Copies ALICE's whole reply (as Markdown text, the way she wrote it).
  copyReply(index: number) {
    copyText(this.messages()[index].text).then((ok) => {
      if (!ok) return;
      this.copied.set(index);
      setTimeout(() => this.copied.set(null), 1500);
    });
  }

  // Edit / Regenerate need your message's saved id (or a temporary chat, which keeps everything in the browser).
  canAnswerAgain(index: number): boolean {
    const msg = this.messages()[index];
    return !this.sending() && msg?.role === 'user' && (this.temporary() || msg.id !== undefined);
  }

  // How many messages come after this one (they're removed when you send an edit).
  messagesAfter(index: number): number {
    return this.messages().length - index - 1;
  }

  startEdit(index: number) {
    if (!this.canAnswerAgain(index)) return;
    this.editing.set(index);
    this.editDraft.set(this.messages()[index].text);
  }

  cancelEdit() {
    this.editing.set(null);
  }

  // "Save & send": your message gets the new text, and ALICE answers it again.
  saveEdit() {
    const index = this.editing();
    if (index === null) return;
    const text = this.editDraft().trim();
    if (!text && !this.messages()[index].attachments?.length) return;
    if (this.answerAgain(index, text)) this.editing.set(null);
  }

  // ↻ on ALICE's reply: she answers your message before it again.
  regenerate(replyIndex: number) {
    const userIndex = replyIndex - 1;
    if (this.messages()[userIndex]?.role === 'user') this.answerAgain(userIndex, this.messages()[userIndex].text);
  }

  // Removes everything after your message (here and on the server) and streams a new answer.
  // Returns false if it didn't start (e.g. you cancelled the warning).
  private answerAgain(userIndex: number, text: string): boolean {
    // Not during a fade: this chat is on its way out (maybe deleted), and the keyboard can still reach its buttons.
    if (this.fading() || !this.canAnswerAgain(userIndex)) return false;
    const later = this.messages().slice(userIndex + 1);
    // Claude's file changes in those replies stay in your files; their Undo buttons would be gone.
    const unUndone = later.some((m) => m.undo && m.undo.state !== 'done' && m.undo.state !== 'gone');
    if (unUndone && !this.confirmAction(
      "A reply you're replacing has Claude's file changes. They stay in your files, and its Undo button will be gone. Continue?")) {
      return false;
    }

    const msg = this.messages()[userIndex];
    const temporary = this.temporary();
    this.messages.update((list) => [...list.slice(0, userIndex), { ...msg, text }]);
    // Temporary chats: the browser sends the chat so far, and the files again (they were never saved).
    const history = temporary ? this.messages().slice(0, userIndex).map(({ role, text }) => ({ role, text })) : undefined;
    const files = temporary
      ? (msg.attachments ?? []).filter((a) => a.url.startsWith('data:'))
          .map(({ name, contentType, url }) => ({ name, contentType, base64: url.slice(url.indexOf(',') + 1) }))
      : [];
    this.streamReply({
      conversationId: temporary ? null : this.conversationId(),
      message: text,
      requestId: crypto.randomUUID(),
      temporary,
      history,
      attachments: files.length ? files : undefined,
      answerAgainFrom: temporary ? undefined : msg.id,
      agent: this.agent(),
      claudeSession: this.temporaryClaudeSession(),
    }, false);
    return true;
  }

  // window.confirm, in one place so tests can answer it.
  confirmAction(question: string): boolean {
    return globalThis.confirm?.(question) ?? true;
  }

  onEditKeydown(event: KeyboardEvent) {
    if (event.key === 'Escape') this.cancelEdit();
    else if (event.key === 'Enter' && !event.shiftKey) {
      event.preventDefault();
      this.saveEdit();
    }
  }

  // ---- Her voice (stage 2 training): 👍 "sounds like her" or ✏️ how she should have said it ----

  readonly rewriting = signal<number | null>(null); // which of her replies has the rewrite box open
  readonly rewriteDraft = signal('');
  readonly voiceError = signal<{ index: number; text: string } | null>(null);

  // Saved replies (not temporary), finished, and without tools or Claude: the steps in between aren't
  // stored, so those replies can't be trained on (the server refuses them too).
  canMarkVoice(index: number): boolean {
    const msg = this.messages()[index];
    return !!msg && msg.role === 'alice' && msg.id !== undefined && !this.temporary()
      && !(this.sending() && index === this.messages().length - 1)
      && !msg.tools?.length && !msg.work?.length
      && !!msg.text && !msg.text.endsWith('*(stopped)*');
  }

  // 👍: on → off → on. Only her own model's replies (approving another AI's reply would teach her its voice).
  toggleApprove(index: number) {
    const msg = this.messages()[index];
    if (!this.canMarkVoice(index) || !msg.ownModel) return;
    this.saveVoice(index, msg.voice?.kind === 'approved' ? null : { kind: 'approved' });
  }

  startRewrite(index: number) {
    const msg = this.messages()[index];
    if (!this.canMarkVoice(index)) return;
    this.rewriting.set(index);
    this.rewriteDraft.set(msg.voice?.kind === 'rewritten' && msg.voice.text ? msg.voice.text : msg.text);
    this.voiceError.set(null);
  }

  cancelRewrite() {
    this.rewriting.set(null);
  }

  saveRewrite() {
    const index = this.rewriting();
    const text = this.rewriteDraft().trim();
    if (index === null || !text) return;
    this.saveVoice(index, { kind: 'rewritten', text }, () => this.rewriting.set(null));
  }

  // "Remove": she won't learn from this reply.
  removeVoice(index: number) {
    this.saveVoice(index, null, () => this.rewriting.set(null));
  }

  private saveVoice(index: number, mark: VoiceMark | null, done?: () => void) {
    const msg = this.messages()[index];
    if (msg.id === undefined) return;
    const before = msg.voice;
    this.updateMessage(index, { voice: mark ?? undefined }); // show it right away
    this.voiceError.set(null);
    this.chat.markVoice(msg.id, mark).subscribe({
      next: () => {
        done?.();
      },
      error: (err) => {
        this.updateMessage(index, { voice: before }); // put it back
        this.voiceError.set({ index, text: typeof err?.error === 'string' ? err.error : "Couldn't save that. Please try again." });
      },
    });
  }

  onRewriteKeydown(event: KeyboardEvent) {
    if (event.key === 'Escape') this.cancelRewrite();
    else if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      this.saveRewrite();
    }
  }

  // ---- Undo a Claude task: click Undo → "are you sure?" → Yes, undo ----

  // First click: show what Undo would do, with Yes / Cancel.
  askUndo(index: number) {
    this.setUndo(index, { state: 'confirm', error: undefined });
  }

  cancelUndo(index: number) {
    this.setUndo(index, { state: 'available' });
  }

  // "Yes, undo": the server puts the files back, and adds a note to the reply (shown right away).
  confirmUndo(index: number) {
    const undo = this.messages()[index]?.undo;
    if (!undo) return;
    this.setUndo(index, { state: 'working' });
    this.chat.undo(undo.id).subscribe({
      next: (result) => {
        const text = this.messages()[index].text;
        this.updateMessage(index, { text: `${text}\n\n${result.note}` });
        this.setUndo(index, { state: 'done' });
      },
      error: (err) => {
        // 404: already undone (or the copies are gone). Anything else: e.g. the task is still running.
        if (err?.status === 404) this.setUndo(index, { state: 'gone', error: "These changes can't be undone anymore." });
        else this.setUndo(index, { state: 'available', error: typeof err?.error === 'string' ? err.error : 'Undo failed. Please try again.' });
      },
    });
  }

  private setUndo(index: number, changes: Partial<UndoState>) {
    const undo = this.messages()[index]?.undo;
    if (undo) this.updateMessage(index, { undo: { ...undo, ...changes } });
  }

  private opening?: Subscription; // the saved chat being loaded (cancelled if you pick something else)
  private readonly deletedIds = new Set<number>(); // chats you deleted, so one that was already opening can't come back

  // Show a saved chat: ask the server for its messages and put them on screen.
  // fade: true when you click a chat; false when the page opens, where there's nothing to fade out.
  // The messages are loaded before the fade starts, so a slow server never leaves the screen empty.
  openChat(id: number, fade = false) {
    this.opening?.unsubscribe(); // clicked two chats quickly: only the last one opens
    const show = (change: () => void) => {
      // The chat that's already open just reloads. (During a fade it has to wait its turn, to replace what was coming.)
      if (this.fading() || (fade && id !== this.conversationId())) this.fadeTo(change);
      else change();
    };
    const startFresh = () => {
      this.temporary.set(false);
      this.newChat();
    };
    this.opening = this.chat.getMessages(id).subscribe({
      next: (stored) => show(() => {
        if (this.deletedIds.has(id)) return startFresh(); // deleted while it was loading or fading in
        this.temporary.set(false); // only now: until then, the chat on screen may still be a temporary one
        this.conversationId.set(id);
        saveChat(id);
        // Who it's with: whoever replied in it (or what the chat list says), otherwise ALICE.
        const listed = this.conversations().find((c) => c.id === id)?.agent;
        const replier = stored.find((m) => m.role !== 'user')?.role;
        this.agent.set(replier && replier !== 'user' ? replier : listed ?? 'alice');
        this.messages.set(stored.map((m) => {
          const message: ChatMessage = {
            id: m.id, // yours: for Edit / Regenerate; hers: for 👍 / ✏️
            role: m.role,
            ownModel: m.ownModel ?? false,
            voice: m.voice ?? undefined,
            text: m.text,
            imageUrl: m.imageUrl,
            attachments: m.attachments?.length ? m.attachments : undefined,
            time: new Date(m.createdAt), // the server sends the date as text; turn it back into a Date
          };
          // Replay Claude's saved events, so its work looks the same as when it happened.
          return (m.agentLog ?? []).reduce(applyAgentEvent, message);
        }));
      }),
      error: (err) => {
        console.log(err); // e.g. the chat was deleted: just start fresh
        show(startFresh);
      },
    });
  }

  // ---- The chat list on the left (see sidebar.ts) ----

  // Shown at first on wide screens; on phones it opens over the chat with ☰.
  readonly sidebarOpen = signal(isWideScreen());
  private searchText = '';
  private readonly searches = new Subject<string>();

  // You typed in the search box: ask the server (waiting 250 ms after the last key, so not every letter).
  onSearch(query: string) {
    this.searchText = query;
    this.searches.next(query);
  }

  // A chat in the list was clicked (on phones the list closes again).
  openFromSidebar(id: number) {
    if (this.sending()) return;
    this.openChat(id, true);
    if (!isWideScreen()) this.sidebarOpen.set(false);
  }

  // "New chat": a saved chat (not a temporary one), with whoever's button is lit.
  newChatFromSidebar() {
    if (this.sending()) return;
    this.opening?.unsubscribe(); // a chat still loading: you want a new one instead
    if (!this.fading() && this.messages().length === 0) {
      this.setTemporary(false); // already empty: nothing to fade
    } else {
      this.fadeToNewChat(this.pickedAgent(), false); // clicked Claude, then New chat during the fade: still Claude
    }
    if (!isWideScreen()) this.sidebarOpen.set(false);
  }

  renameChat({ id, title }: { id: number; title: string }) {
    this.conversations.update((list) => list.map((c) => (c.id === id ? { ...c, title } : c))); // show it right away
    this.chat.renameConversation(id, title).subscribe({
      error: (err) => {
        console.log(err);
        this.loadConversations(); // put the real names back
      },
    });
  }

  deleteChat(id: number) {
    this.chat.deleteConversation(id).subscribe({
      next: () => {
        this.deletedIds.add(id);
        this.conversations.update((list) => list.filter((c) => c.id !== id));
        if (id !== this.conversationId() || this.sending()) return;
        // It was open: forget it right away, and fade to an empty chat
        // (unless it's already fading out to something else you picked).
        saveChat(null);
        if (!this.fading()) this.fadeToNewChat(this.agent(), this.temporary());
      },
      error: (err) => console.log(err),
    });
  }

  // Start over: empty screen, and the next message creates a new conversation.
  newChat() {
    this.conversationId.set(null);
    this.messages.set([]);
    this.claudeSession.set(null);
    this.hour.set(this.currentHour()); // the greeting shows again: is it still morning?
    saveChat(null);
  }

  // Switching temporary on or off always starts a fresh chat, so the two never mix. Works with all three.
  setTemporary(on: boolean) {
    this.finishFade();
    this.opening?.unsubscribe(); // a chat still loading must not replace the new one
    this.newChat();
    this.temporary.set(on);
  }

  // ALICE | DEWEY | Claude: choosing who to talk to starts a fresh chat with them (a chat is always with one of them).
  // A temporary chat stays temporary: you're switching who you talk to, not whether it's saved.
  setAgent(agent: Agent) {
    if (this.sending() || (agent === this.agent() && this.messages().length === 0)) return;
    this.newChat();
    this.agent.set(agent);
  }

  // ---- The fade when you switch agents or Temporary, open or delete a chat, or click New chat ----
  readonly fading = signal(false); // true while the old chat fades out (class "fading")
  readonly switchingTo = signal<Agent | null>(null); // the agent you picked, during that fade (null = none)
  readonly pickedAgent = computed(() => this.switchingTo() ?? this.agent()); // whose button is lit: right away
  // The same two for the Temporary switch, so it moves as soon as you click it.
  private readonly switchingTemporary = signal<boolean | null>(null);
  readonly pickedTemporary = computed(() => this.switchingTemporary() ?? this.temporary());
  private fadeTimer?: ReturnType<typeof setTimeout>;
  private afterFade?: () => void; // what to do once nothing shows: start a new chat, or show the saved one

  switchAgent(agent: Agent) {
    if (this.sending()) return;
    this.opening?.unsubscribe(); // a chat still loading: you want this agent instead
    if (!this.fading() && agent === this.agent() && this.messages().length === 0) return; // already there
    this.fadeToNewChat(agent, this.pickedTemporary());
  }

  // The Temporary switch. It fades on an empty chat too.
  switchTemporary(on: boolean) {
    this.opening?.unsubscribe(); // a chat still loading: you want a new one instead
    this.fadeToNewChat(this.pickedAgent(), on);
  }

  // Fade to an empty chat. The callers pass on what you already picked during this fade, so quickly clicking
  // Temporary and then Claude gives you a temporary chat with Claude (not a saved one).
  private fadeToNewChat(agent: Agent, temporary: boolean) {
    this.fadeTo(() => {
      // Not setTemporary(): it would also stop a saved chat you clicked during this fade, which opens next.
      this.newChat();
      this.temporary.set(temporary);
      this.setAgent(agent);
    });
    this.switchingTo.set(agent);
    this.switchingTemporary.set(temporary);
  }

  // Fade out, and once nothing shows, make the change and fade back in.
  // Called again during the fade, only the last change happens.
  private fadeTo(change: () => void) {
    this.afterFade = change;
    this.switchingTo.set(null); // fadeToNewChat sets these two again
    this.switchingTemporary.set(null);
    if (this.fading()) return; // the timer is already running
    this.fading.set(true);
    this.fadeTimer = setTimeout(() => this.finishFade(), FADE_MS);
  }

  // Make the change now. Runs when the fade out ends, or sooner if you send a message during it.
  // Does nothing if there's no fade.
  // (Doesn't stop a chat that's still loading: you may have clicked it during this fade, so it opens next.)
  private finishFade() {
    const change = this.afterFade;
    clearTimeout(this.fadeTimer);
    this.afterFade = undefined;
    this.switchingTo.set(null);
    this.switchingTemporary.set(null);
    this.fading.set(false); // takes "fading" off, so it fades back in
    change?.();
  }

  readonly agentName = agentName;

  private loadConversations() {
    this.chat.getConversations(this.searchText).subscribe({
      next: (list) => this.conversations.set(list),
      error: (err) => console.log(err),
    });
  }

  private addMessage(role: ChatMessage['role'], text: string, imageUrl?: string | null) {
    this.messages.update((m) => [...m, { role, text, imageUrl, time: new Date() }]);
  }

  // Change some fields of one message (by its position in the list).
  private updateMessage(index: number, changes: Partial<ChatMessage>) {
    this.messages.update((list) => list.map((m, i) => (i === index ? { ...m, ...changes } : m)));
  }
}

// A reply you stopped: keep what was written, add "(stopped)", and close any approval card still waiting
// (the task it belonged to is gone).
export function stoppedMessage(msg: ChatMessage): ChatMessage {
  return {
    ...msg,
    text: msg.text ? `${msg.text}\n\n*(stopped)*` : '*(stopped)*',
    work: msg.work?.map((w) => (w.kind === 'approval' && w.approval.state === 'waiting'
      ? { kind: 'approval', approval: { ...w.approval, state: 'denied' } }
      : w)),
  };
}

// The start screen's greeting, one piece per line. A.L.I.C.E. goes by the time of day (hour: 0 to 23);
// D.E.W.E.Y. and Claude each have their own line. Change the words here.
export function greetingFor(agent: Agent, hour: number): string[] {
  if (agent === 'dewey') return ['What shall we', 'put in order?'];
  if (agent === 'claude') return ['What are we', 'building today?'];
  const time = hour >= 5 && hour < 12 ? 'morning' : hour >= 12 && hour < 18 ? 'afternoon' : 'evening';
  return [`Good ${time},`, `${USER_NAME}.`];
}

// Who each agent is, on the start screen. Change the words here.
// - tagline: a line in their own voice, under the greeting.
// - Under the message box: the title, what the letters stand for (Claude's name isn't an acronym), the bullets.
export const ABOUT: Record<Agent, { tagline: string; title: string; acronym?: string; lines: string[] }> = {
  alice: {
    tagline: 'I trust you’ve brought me something interesting.',
    title: 'The Executive',
    acronym: 'Autonomous Layered Intelligence Coordination Engine',
    lines: [
      'Primary intelligence and decision-maker.',
      'Handles reasoning, conversation, and delegation.',
      'Oversees the other agents.',
      'Sophisticated, theatrical, and condescending.',
    ],
  },
  claude: {
    tagline: 'Show me the problem, and we’ll work through it step by step.',
    title: 'The Architect',
    lines: [
      'Programming and technical specialist.',
      'Analyzes problems and develops solutions.',
      "Advises and challenges A.L.I.C.E.'s reasoning.",
      'Analytical, pragmatic, and methodical.',
    ],
  },
  dewey: {
    tagline: 'Point me to the clutter, dear friend, and stand back!',
    title: 'The Custodian',
    acronym: 'Data Entropy Warden & Efficiency Yield',
    lines: [
      'Organizes memories, data, files, and tasks.',
      'Identifies redundancy, inconsistencies, and clutter.',
      'Obsessed with order and efficiency.',
      'Rambunctious, eccentric, and comically theatrical.',
    ],
  },
};

// How each one is written on screen.
export function agentName(agent: Agent): string {
  return agent === 'dewey' ? 'D.E.W.E.Y.' : agent === 'claude' ? 'Claude' : 'A.L.I.C.E.';
}

// Milliseconds → "12s" under a minute, "1m 05s" after that.
export function formatElapsed(ms: number): string {
  const seconds = Math.max(0, Math.floor(ms / 1000));
  if (seconds < 60) return `${seconds}s`;
  const minutes = Math.floor(seconds / 60);
  return `${minutes}m ${String(seconds % 60).padStart(2, '0')}s`;
}

