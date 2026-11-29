using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenAI.Responses;
using ALICE.Server.Data;
using ALICE.Server.Prompts;
using ALICE.Server.Brain;

namespace ALICE.Server.Services;

// What Angular sends.
// - ConversationId: null for the first message of a new chat.
// - RequestId: a random Id per message, so a retried request isn't processed twice.
// - Temporary: true = nothing is saved and memory can't change; then History carries the chat so far
//   (because the server keeps nothing for temporary chats).
// - Attachments: files you attached (screenshots, PDFs, code files), as base64 text.
public record ChatRequest(
    int? ConversationId,
    string Message,
    string? RequestId = null,
    bool Temporary = false,
    List<HistoryItem>? History = null,
    List<AttachmentUpload>? Attachments = null,
    int? AnswerAgainFrom = null,    // Edit / Regenerate: answer this saved message of yours again (Message = its text)
    string? SecondOpinion = null,   // Claude's second opinion: "off" (default), "auto" or "always". The page no longer
                                    // sends it (its picker is removed for now), so A.L.I.C.E. never consults Claude.
    string? Agent = null,           // who a NEW chat is with: "alice" (default), "dewey" or "claude"; ignored for existing chats
    string? ClaudeSession = null);  // TEMPORARY chats with Claude: the session to continue (the browser keeps it)

// Thrown when an attachment isn't allowed (wrong type, too big, too many); the message says why.
public class AttachmentRejectedException(string reason) : Exception(reason);

public record HistoryItem(string Role, string Text);

// What Angular gets back. ConversationId is null for temporary chats.
// ImageUrl is null unless ALICE created an image ("/api/images/4", or a data: URL in temporary chats).
// UserMessageId: the id of your saved message (for Edit / Regenerate); null in temporary chats.
// AliceMessageId: her saved reply's id (for 👍 / ✏️); OwnModel: true when her own model wrote it.
// ClaudeSession: temporary chats with Claude only, the session the browser sends back with the next message.
public record ChatResponse(int? ConversationId, string Reply, string? ImageUrl, int? UserMessageId = null,
    int? AliceMessageId = null, bool OwnModel = false, string? ClaudeSession = null);

public class ConversationNotFoundException(int id) : Exception($"Conversation {id} does not exist.");

// Everything that happens for one message, from saving it to saving ALICE's reply.
// Used by ChatController for both the normal endpoint and the streaming endpoint
// (onDelta = null means "don't stream").
public class ChatPipeline(
    AliceDbContext db, OpenAIService ai, MemoryService memory, HistoryService history,
    ConversationLocks locks, IEmbedder embedder, ClaudeAgentClient claude, ApprovalBroker approvals,
    IClaudeCritic critic, Callosum callosum, SelfFiles selfFiles, OllamaChat ownModel, DeweyChat dewey, DeweyInspector inspector, AgentSettings agentSettings,
    IOpenAITools openAITools, IPaidToolUsage paidToolUsage, PaidToolChooser toolChooser,
    IWebHostEnvironment env, ILogger<ChatPipeline> logger)
{
    // Temporary chats only send this many earlier messages from the browser.
    private const int MaxTemporaryHistory = 20;

    // Her instructions: core.md + self.md plus her tool rules (see Brain/Identity/Callosum.cs).
    // They don't change between requests (no facts or summary in them), so OpenAI can cache them.
    // Her own model only hears about the tools it really has.
    private string Instructions => ownModel.Enabled ? callosum.OwnModelText : callosum.Text;

    private const string TemporaryNote = """
        This is a TEMPORARY chat: nothing in it will be saved, and you cannot save, update, or forget facts here.
        If the user asks you to remember something, explain that temporary chats don't change your memory.
        """;

    // Filled in while ALICE answers.
    private Image? newImage;
    private int webSearches;
    private int? contextTokens;
    private List<HistoryItem> chatSoFar = [];   // your messages and hers, for choosing a paid tool (PaidToolChooser.cs)
    private PaidToolSession? paidTools;   // web search and images for her own model (null when OpenAI writes her reply)
    private int ownInputTokens, ownOutputTokens;   // her own model's tokens (free, but shown like OpenAI's)
    private List<int> visibleIds = [];

    // Set by Handle: where live events go, and the "user left" signal (stops Claude too).
    private Func<object, Task>? onEvent;
    private Conversation? currentConversation;   // the chat being answered (null in temporary chats)
    private readonly System.Text.StringBuilder streamedText = new();   // ALICE's words so far (for Stop)
    private bool stopped;                        // true after you pressed Stop
    private CancellationToken cancel;
    private decimal claudeCost;   // what Claude tasks cost during this message (from the Agent SDK's estimate)
    private readonly List<JsonElement> agentLog = [];   // everything Claude showed, saved on the reply

    // Claude's second opinion (consult_claude).
    private string secondOpinion = "off";   // "off", "auto" or "always" (from the request)
    private string consultContext = "";     // what Claude reads besides the question and draft: facts, summary, recent chat
    private bool consulted;                 // at most one second opinion per message
    private string? consultVerdict;         // Claude's verdict, for the tool trace

    // onDelta: receives each piece of ALICE's reply text (streaming).
    // onEvent: receives other live events for the chat, like Claude's progress and approval cards.
    public async Task<ChatResponse> Handle(ChatRequest request, Func<string, Task>? onDelta = null,
        Func<object, Task>? onEvent = null, CancellationToken cancel = default)
    {
        this.onEvent = onEvent;
        this.cancel = cancel;
        secondOpinion = request.SecondOpinion is "auto" or "always" ? request.SecondOpinion : "off";
        List<Attachment> uploads = DecodeAttachments(request.Attachments);   // checked before anything is saved

        // Temporary chats: nothing is saved, with whoever you picked.
        if (request.Temporary)
            return Conversation.AgentFrom(request.Agent) switch
            {
                Conversation.Dewey => await HandleTemporaryDewey(request, uploads, onDelta),
                Conversation.Claude => await HandleTemporaryClaude(request, uploads, onDelta),
                _ => await HandleTemporary(request, uploads, onDelta),
            };

        // 0. Retry protection: has this exact request (same RequestId) been seen before?
        Message? earlier = request.RequestId is null ? null
            : await db.Messages.FirstOrDefaultAsync(m => m.RequestId == request.RequestId);

        // 1. Find the conversation, or start a new one.
        Conversation? conversation;
        if (earlier is not null)
            conversation = await db.Conversations.FindAsync(earlier.ConversationId);
        else if (request.ConversationId is int id)
            conversation = await db.Conversations.FindAsync(id) ?? throw new ConversationNotFoundException(id);
        else
        {
            conversation = new Conversation
            {
                Title = MakeTitle(request.Message.Length > 0 ? request.Message : uploads[0].FileName),
                Agent = Conversation.AgentFrom(request.Agent),
            };
            db.Conversations.Add(conversation);
            await db.SaveChangesAsync();
        }

        // Only one message per conversation at a time (a second tab waits here).
        using (await locks.Acquire(conversation!.Id))
        {
            currentConversation = conversation;   // ask_claude reads/saves this chat's Claude session
            // 2. Save the user's message, unless this is a retry.
            Message userMessage;
            if (earlier is not null)
            {
                ChatResponse? done = await FindAnswer(earlier);
                if (done is not null)
                {
                    logger.LogInformation("Request {RequestId} was already answered; returning the saved reply.", request.RequestId);
                    if (onDelta is not null) await onDelta(done.Reply);
                    return done;
                }
                userMessage = earlier;   // seen before but never answered (it failed): answer it now
            }
            else if (request.AnswerAgainFrom is int again)
            {
                // Edit / Regenerate: your saved message (with its new text), everything after it removed.
                userMessage = await AnswerAgain.Prepare(db, conversation, again, request.Message, request.RequestId);
            }
            else
            {
                userMessage = new Message
                {
                    ConversationId = conversation.Id, Role = "user", Text = request.Message, RequestId = request.RequestId,
                    Attachments = uploads,
                };
                db.Messages.Add(userMessage);
                await db.SaveChangesAsync();
                SaveForClaude(uploads);   // copies Claude can open (see UploadsFolder)
            }

            // A chat with DEWEY: he answers instead, and none of ALICE's steps below run.
            if (conversation.Agent == Conversation.Dewey)
                return await AnswerAsDewey(conversation, userMessage, onDelta);
            // A chat with Claude directly: your message is the task.
            if (conversation.Agent == Conversation.Claude)
                return await AnswerAsClaude(conversation, userMessage, onDelta);

            memory.ConversationId = conversation.Id;
            memory.SourceMessageId = userMessage.Id;

            // 3. Load the messages not yet in the summary, and fold the oldest if the chat got too big.
            await db.Entry(conversation).ReloadAsync();   // another tab may have just changed the summary
            var recent = await db.Messages
                .Where(m => m.ConversationId == conversation.Id && m.Id > conversation.SummarizedUpToId)
                .OrderBy(m => m.Id)
                .ToListAsync();
            recent = await FoldIfNeeded(conversation, recent);
            visibleIds = recent.Select(m => m.Id).ToList();

            // 4. Build what ALICE reads: reference data first (facts + summary), then the recent messages.
            var memories = await db.Memories.OrderBy(m => m.Id).ToListAsync();
            var repliesWithImages = await db.Images
                .Where(i => i.Message.ConversationId == conversation.Id)
                .Select(i => i.MessageId)
                .ToListAsync();

            // Your attachments in the recent messages. Only the newest few messages send the files themselves
            // (pictures and documents cost tokens every time); older ones just mention them by name.
            var recentIds = recent.Select(m => m.Id).ToList();
            var withContent = recent.TakeLast(AttachmentsSentForLast).Select(m => m.Id).ToList();
            var files = await db.Attachments.Where(a => withContent.Contains(a.MessageId)).ToListAsync();
            var olderFiles = await db.Attachments
                .Where(a => recentIds.Contains(a.MessageId) && !withContent.Contains(a.MessageId))
                .Select(a => new Attachment { Id = a.Id, MessageId = a.MessageId, FileName = a.FileName, ContentType = a.ContentType })
                .ToListAsync();   // (no file bytes loaded)

            string referenceData = ReferenceData.Build(MemoryTools.Describe(memories), conversation.Summary, await LatestJournal());
            chatSoFar = recent.Where(m => m.Role is "user" or "alice").Select(m => new HistoryItem(m.Role, m.Text)).ToList();
            consultContext = ConsultContext(referenceData, chatSoFar);
            List<ResponseItem> input =
            [
                ResponseItem.CreateUserMessageItem(referenceData),
            ];
            AddVoiceExamples(input);
            foreach (var m in recent)
            {
                if (m.Role == "alice" && repliesWithImages.Contains(m.Id))
                    input.Add(ResponseItem.CreateAssistantMessageItem(WebSources.Remove(m.Text) + "\n[You created an image with this reply.]"));
                else if (m.Role == "alice" || m.Role == "memory")
                    input.Add(ResponseItem.CreateAssistantMessageItem(WebSources.Remove(m.Text)));   // her replies and her own memory notes
                else
                    input.Add(UserItem(m.Text,
                        files.Where(f => f.MessageId == m.Id).ToList(),
                        olderFiles.Where(f => f.MessageId == m.Id).ToList(),
                        canUseClaude: true));
            }

            // 5. Ask OpenAI. Tools run along the way.
            string reply = await AskAliceOrStopped(Instructions, input, memoryTools: true, onDelta);

            // 6. If she saved or changed facts that overlap others, tidy them (carefully).
            if (!stopped)
                await memory.RunCleanupIfNeeded();   // (skipped after Stop: no more AI calls)

            // 7. Save memory notes, then her reply with its image, token usage and cost.
            // (What her own model's web searches and images cost is in PaidToolUses instead.)
            decimal? cost = ai.EstimateCost(webSearches, newImage is null || ownModel.Enabled ? 0 : 1);
            if (claudeCost > 0)
                cost = (cost ?? 0) + claudeCost;   // Claude's cost is always known; OpenAI's needs prices set
            foreach (string note in memory.Notes)
                db.Messages.Add(new Message { ConversationId = conversation.Id, Role = "memory", Text = "[memory] " + note });
            var aliceMessage = new Message
            {
                ConversationId = conversation.Id,
                Role = "alice",
                Text = reply,
                Model = ModelName,
                Image = newImage,
                InputTokens = ai.InputTokens + ownInputTokens,
                CachedTokens = ai.CachedTokens,
                OutputTokens = ai.OutputTokens + ownOutputTokens,
                ReasoningTokens = ai.ReasoningTokens,
                ContextTokens = contextTokens,
                CostUsd = cost,
                AgentLog = agentLog.Count == 0 ? null : JsonSerializer.Serialize(agentLog),
            };
            db.Messages.Add(aliceMessage);
            await db.SaveChangesAsync();
            ai.LogUsage(cost);

            // 8. Make both messages findable by meaning right away (if this fails, the background job catches up).
            await EmbedNow(userMessage, aliceMessage);

            string? imageUrl = newImage is null ? null : $"/api/images/{newImage.Id}";
            return new ChatResponse(conversation.Id, reply, imageUrl, userMessage.Id, aliceMessage.Id, ownModel.Enabled);
        }
    }

    // DEWEY's reply (see Brain/Dewey/DeweyChat.cs), saved with Role "dewey". Everything stays on this computer:
    // no OpenAI (no summary, no embeddings), no memory changes, no Claude.
    // When you ask him to inspect ("inspect", "tidy up her memory", see DeweyInspector.AskedFor), his inspection
    // runs first (plain code); each finding is shown as a card to approve or skip (and saved with his reply),
    // and he comments on them.
    private async Task<ChatResponse> AnswerAsDewey(Conversation conversation, Message userMessage,
        Func<string, Task>? onDelta)
    {
        string? inspection = null;
        if (DeweyInspector.AskedFor(userMessage.Text))
        {
            List<Finding> findings = await inspector.Inspect(skipChat: conversation.Id);
            foreach (Finding f in findings)
                await ShowAndRecord(JsonSerializer.SerializeToElement(f, WebJson));
            inspection = DeweyInspector.Summary(findings);
        }

        DeweyReply reply = await dewey.Answer(conversation.Id, onDelta, cancel, inspection);
        var deweyMessage = new Message
        {
            ConversationId = conversation.Id,
            Role = Conversation.Dewey,
            Text = reply.Text,
            Model = OwnModelPrefix + dewey.Model,
            InputTokens = reply.InputTokens,
            OutputTokens = reply.OutputTokens,
            ContextTokens = reply.InputTokens,
            CostUsd = 0,   // his own model: free
            AgentLog = agentLog.Count == 0 ? null : JsonSerializer.Serialize(agentLog),   // the cards
        };
        db.Messages.Add(deweyMessage);
        await db.SaveChangesAsync(CancellationToken.None);   // saved even after Stop, like ALICE's
        logger.LogInformation("DEWEY: {In:N0} tokens in, {Out:N0} out.", reply.InputTokens, reply.OutputTokens);
        return new ChatResponse(conversation.Id, reply.Text, null, userMessage.Id, deweyMessage.Id, OwnModel: false);
    }

    // A chat with Claude directly (no ALICE in between): your message goes to the coding agent as a task,
    // continuing this chat's Claude session, so Claude remembers the conversation. Its progress, plan and
    // approval cards stream into the reply exactly as when ALICE asks it, and every edit and command still
    // needs your OK. There's no "Let Claude work?" card first: you typed the task yourself, here.
    // Saved with Role "claude", so ALICE's journal, search and training never see it.
    private async Task<ChatResponse> AnswerAsClaude(Conversation conversation, Message userMessage,
        Func<string, Task>? onDelta)
    {
        var (reply, cost, session) = await RunClaude(ClaudeTask(userMessage), conversation.ClaudeSessionId, onDelta);
        if (session is not null)
            conversation.ClaudeSessionId = session;   // the next message continues it

        var claudeMessage = new Message
        {
            ConversationId = conversation.Id,
            Role = Conversation.Claude,
            Text = reply,
            Model = "claude:" + agentSettings.Model,
            CostUsd = cost,
            AgentLog = agentLog.Count == 0 ? null : JsonSerializer.Serialize(agentLog),
        };
        db.Messages.Add(claudeMessage);
        await db.SaveChangesAsync(CancellationToken.None);   // saved even after Stop, with what Claude did
        return new ChatResponse(conversation.Id, reply, null, userMessage.Id, claudeMessage.Id, OwnModel: false);
    }

    // One task for Claude, directly (saved or temporary chats). Returns its report (or why it didn't run),
    // its cost, and its session (to continue next time).
    private async Task<(string Reply, decimal Cost, string? Session)> RunClaude(string task, string? resume,
        Func<string, Task>? onDelta)
    {
        string reply;
        decimal cost = 0;
        string? session = null;
        if (onEvent is null)
            reply = "Claude can only be used in the live (streaming) chat.";
        else if (!await claude.IsRunning())
            reply = "Claude's worker isn't running right now (the server log says why).";
        else
        {
            try
            {
                AgentResult result = await claude.RunTask(task, resume, planFirst: false, ShowAndRecord, cancel);
                cost = result.CostUsd;
                session = result.SessionId;
                logger.LogInformation("Claude (direct) finished in {Turns} turn(s), about ${Cost:0.00}.", result.Turns, result.CostUsd);
                reply = result.Report.Trim().Length > 0 ? result.Report.Trim()
                    : result.IsError ? "Claude stopped with a problem and didn't say what." : "Done.";
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                reply = StoppedMark;   // you pressed Stop: the task was stopped too
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Claude task (direct) failed.");
                reply = $"Claude's task failed: {ex.Message}";
            }
        }
        if (onDelta is not null && reply != StoppedMark)
            await onDelta(reply);
        return (reply, cost, session);
    }

    // A TEMPORARY chat with D.E.W.E.Y.: nothing saved, the browser sends the chat so far. No inspection here:
    // his cards need a saved reply to be approved on.
    private async Task<ChatResponse> HandleTemporaryDewey(ChatRequest request, List<Attachment> uploads, Func<string, Task>? onDelta)
    {
        var chat = (request.History ?? []).TakeLast(MaxTemporaryHistory)
            .Select(h => (h.Role == "user", h.Text))
            .Append((true, (request.Message + string.Concat(uploads.Select(u => $"\n[Attached: {u.FileName}. You can't open files yet.]"))).Trim()))
            .ToList();
        DeweyReply reply = await dewey.AnswerTemporary(chat, onDelta, cancel);
        return new ChatResponse(null, reply.Text, null);
    }

    // A TEMPORARY chat with Claude: the chat isn't saved, but Claude's work is real (files it changes stay
    // changed). The browser keeps Claude's session and sends it back, so Claude still remembers the conversation.
    // Attachments aren't saved either, so Claude can't open them.
    private async Task<ChatResponse> HandleTemporaryClaude(ChatRequest request, List<Attachment> uploads, Func<string, Task>? onDelta)
    {
        string task = string.Join("\n", uploads
            .Select(u => $"[Attached: {u.FileName}, but in a temporary chat it isn't saved anywhere you can open]")
            .Prepend(request.Message).Where(t => t.Length > 0));
        var (reply, cost, session) = await RunClaude(task, request.ClaudeSession, onDelta);
        logger.LogInformation("Claude (temporary chat): about ${Cost:0.00}.", cost);
        return new ChatResponse(null, reply, null, ClaudeSession: session ?? request.ClaudeSession);
    }

    // Your message as Claude's task, with where your attachments were saved (Claude opens them from there).
    private string ClaudeTask(Message userMessage)
    {
        var files = userMessage.Attachments.Select(a => $"[Attached: {a.FileName} — saved at {UploadPath(a).Replace('\\', '/')}]");
        return string.Join("\n", files.Prepend(userMessage.Text).Where(t => t.Length > 0));
    }

    // Which model wrote her reply, saved on it: "ollama:alice:stage1" (her own) or "openai:…".
    public const string OwnModelPrefix = "ollama:";
    private string ModelName => ownModel.Enabled ? OwnModelPrefix + ownModel.Model : "openai:" + ai.Model;

    // The example exchanges from self.md, sent as a short practice conversation right after her reference data,
    // so the real conversation starts with her voice already set (see Callosum.VoiceExamples).
    // They are never saved and the journal never sees them.
    public const string VoiceExamplesNote =
        "Before the real conversation: a few practice exchanges that show your voice. They never happened; " +
        "don't mention or refer to them. The real conversation starts after them.";

    private void AddVoiceExamples(List<ResponseItem> input)
    {
        var examples = callosum.VoiceExamples;
        if (examples.Count == 0 || (ownModel.Enabled && !ownModel.SendIdentity))   // her own model: voice from training only
            return;
        input.Add(ResponseItem.CreateUserMessageItem(VoiceExamplesNote));
        foreach (VoiceExample e in examples)
        {
            input.Add(ResponseItem.CreateUserMessageItem(e.User));
            input.Add(ResponseItem.CreateAssistantMessageItem(e.Alice));
        }
    }

    // Her newest journal entry (usually yesterday's), or null if she hasn't written one yet.
    private Task<JournalEntry?> LatestJournal() =>
        db.JournalEntries.OrderByDescending(j => j.Day).FirstOrDefaultAsync();

    // A temporary chat: ALICE can read her facts and search, but nothing is written to the database.
    private async Task<ChatResponse> HandleTemporary(ChatRequest request, List<Attachment> uploads, Func<string, Task>? onDelta)
    {
        var memories = await db.Memories.OrderBy(m => m.Id).ToListAsync();
        string referenceData = ReferenceData.Build(MemoryTools.Describe(memories), null, await LatestJournal());
        chatSoFar = (request.History ?? []).TakeLast(MaxTemporaryHistory).Append(new HistoryItem("user", request.Message)).ToList();
        consultContext = ConsultContext(referenceData, chatSoFar);
        List<ResponseItem> input =
        [
            ResponseItem.CreateUserMessageItem(referenceData),
        ];
        AddVoiceExamples(input);
        foreach (var item in (request.History ?? []).TakeLast(MaxTemporaryHistory))
        {
            if (item.Role == "alice")
                input.Add(ResponseItem.CreateAssistantMessageItem(WebSources.Remove(item.Text)));
            else
                input.Add(ResponseItem.CreateUserMessageItem(item.Text));
        }
        input.Add(UserItem(request.Message, uploads, [], canUseClaude: false));   // attachments: this message only, never saved

        string reply = await AskAliceOrStopped(Instructions + "\n\n" + TemporaryNote, input, memoryTools: false, onDelta);
        decimal? cost = ai.EstimateCost(webSearches, newImage is null || ownModel.Enabled ? 0 : 1);
        ai.LogUsage(claudeCost > 0 ? (cost ?? 0) + claudeCost : cost);

        // The image isn't stored, so it's sent back inside the URL itself (a "data:" URL).
        string? imageUrl = newImage is null ? null
            : $"data:{newImage.ContentType};base64,{Convert.ToBase64String(newImage.Data)}";
        return new ChatResponse(null, reply, imageUrl);
    }

    private async Task<string> AskAlice(string instructions, List<ResponseItem> input, bool memoryTools, Func<string, Task>? onDelta)
    {
        if (ownModel.Enabled)
            return await AskOwnModel(instructions, input, memoryTools, onDelta);

        CreateResponseOptions options = new()
        {
            Instructions = instructions,

            // The Responses API lets her think AND use tools together.
            ReasoningOptions = new() { ReasoningEffortLevel = ResponseReasoningEffortLevel.Medium },

            // OpenAI keeps no conversation state for us (OpenAIService sets that), so ask for her
            // (encrypted) reasoning back to hand it to her again during a tool round.
            IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent },
        };
        // Her tools (defined in Prompts/, and Brain/ for memory and history).
        // Run by OpenAI:
        options.Tools.Add(WebSearchTools.Tool);
        options.Tools.Add(ImageTools.Tool);
        // Run by our server (see RunTool). Temporary chats can't change stored data,
        // so they only get search_history.
        options.Tools.Add(HistoryTools.SearchDefinition);
        options.Tools.Add(SelfFileTools.Definition);   // read-only, so every chat may use it
        if (memoryTools)
        {
            options.Tools.Add(MemoryTools.Definition);
            options.Tools.Add(MemoryTools.UpdateDefinition);
            options.Tools.Add(MemoryTools.ForgetDefinition);
            options.Tools.Add(HistoryTools.EraseDefinition);
            // Claude needs the live chat (to show approval cards), so only when streaming.
            if (onEvent is not null)
                options.Tools.Add(ClaudeTools.Definition);
        }
        // Claude's second opinion: only when you turned it on. It changes nothing, so any chat may use it.
        // "Always" is an instruction, not a forced tool call, so coding requests can go straight to ask_claude.
        if (secondOpinion != "off" && critic.IsAvailable)
        {
            options.Tools.Add(ConsultTools.Definition);
            if (secondOpinion == "always")
                options.Instructions += "\n\n" + ConsultTools.AlwaysNote;
        }

        foreach (var item in input)
            options.InputItems.Add(item);

        // ALICE may call tools, then reply. Stop after a few rounds just in case.
        for (int round = 0; round < 6; round++)
        {
            ResponseResult response = onDelta is null
                ? await ai.RespondAsync(options, cancel)
                : await ai.RespondStreamingAsync(options, text =>
                {
                    streamedText.Append(text);   // kept in case you press Stop
                    return onDelta(text);
                }, cancel);

            // The first call's input size = how big the conversation really is (used for folding next time).
            contextTokens ??= response.Usage?.InputTokenCount;

            // Web searches cost extra, so count and log them.
            int searches = response.OutputItems.OfType<WebSearchCallResponseItem>().Count();
            if (searches > 0)
            {
                webSearches += searches;
                logger.LogInformation("ALICE searched the web {Count} time(s).", searches);
                for (int i = 0; i < searches; i++)
                    await Trace(ToolTrace.WebSearch());
            }

            // Did she create an image? Keep it; it's saved to Postgres together with her reply.
            foreach (var image in response.OutputItems.OfType<ImageGenerationCallResponseItem>())
            {
                if (image.ImageResultBytes is not null)
                {
                    newImage = new Image { Data = image.ImageResultBytes.ToArray(), ContentType = ImageTools.ContentType };
                    logger.LogInformation("ALICE created an image ({Size:N0} bytes).", newImage.Data.Length);
                    await Trace(ToolTrace.Image());
                }
            }

            var calls = response.OutputItems.OfType<FunctionCallResponseItem>().ToList();
            if (calls.Count == 0)
            {
                // After making an image, she sometimes replies with no words at all.
                string text = response.GetOutputText();
                if (string.IsNullOrWhiteSpace(text))
                {
                    text = newImage is not null ? "Here's your image." : "Sorry, I didn't come up with a reply. Could you try again?";
                    if (onDelta is not null) await onDelta(text);
                }
                return text;
            }

            // She wants to use a tool. Give back everything she produced (reasoning + tool calls),
            // run each call, and add its result, matched by CallId.
            foreach (var item in response.OutputItems)
                options.InputItems.Add(item);

            foreach (var call in calls)
            {
                string result = await RunTool(call.FunctionName, call.FunctionArguments, memoryTools);
                logger.LogInformation("Tool {Tool} → {Result}", call.FunctionName, result.Split('\n')[0]);
                options.InputItems.Add(ResponseItem.CreateFunctionCallOutputItem(call.CallId, result));
                var use = ToolTrace.Describe(call.FunctionName, call.FunctionArguments);
                await Trace(call.FunctionName == ConsultTools.Name ? ToolTrace.WithVerdict(use, consultVerdict) : use);
            }
        }

        string stuck = "Sorry, I got stuck thinking about that. Could you try again?";
        if (onDelta is not null) await onDelta(stuck);
        return stuck;
    }

    // Her own model (Ollama, see OllamaChat.cs): the same conversation and the same server-run tools, minus what
    // she wasn't trained on yet (Claude's tools).
    // Web search and images: she doesn't call those herself. PaidToolChooser picks one (or none) first, our server
    // asks OpenAI (PaidToolSession.cs), and she answers with the result in front of her.
    // Her identity is the short prompt she was trained with, unless Ollama:SendIdentity is on.
    private async Task<string> AskOwnModel(string instructions, List<ResponseItem> input, bool memoryTools,
        Func<string, Task>? onDelta)
    {
        string system = ownModel.SendIdentity ? instructions
            : OllamaChat.TrainedSystemPrompt + (memoryTools ? "" : "\n\n" + TemporaryNote);
        var messages = new List<System.Text.Json.Nodes.JsonObject> { OllamaChat.Message("system", system) };
        messages.AddRange(OllamaChat.FromResponseItems(input));

        paidTools = new PaidToolSession(openAITools, paidToolUsage, logger);
        var tools = new List<FunctionTool> { HistoryTools.SearchDefinition, SelfFileTools.Definition };
        if (memoryTools)
            tools.AddRange([MemoryTools.Definition, MemoryTools.UpdateDefinition, MemoryTools.ForgetDefinition, HistoryTools.EraseDefinition]);
        var toolList = tools.Select(OllamaChat.Tool).ToList();
        // She can get stuck repeating herself and never stop (once, a joke became "Arrrrr…"),
        // so each answer has a limit: about 1,500 words.
        var options = new System.Text.Json.Nodes.JsonObject { ["num_predict"] = 2048 };

        if (await toolChooser.Choose(chatSoFar, cancel) is { } choice)
        {
            var (result, worked) = await paidTools.Run(choice.Tool, choice.Arguments, cancel);
            if (paidTools.Image is { } made)
                newImage = new Image { Data = made, ContentType = ImageTools.ContentType };
            messages.Add(ToolCallMessage("", [new OllamaToolCall(choice.Tool, choice.Arguments)]));
            AddToolResult(messages, choice.Tool, result);
            if (worked)
                await Trace(ToolTrace.Describe(choice.Tool, choice.Arguments));
        }

        for (int round = 0; round < 6; round++)
        {
            OllamaReply reply = await ownModel.Chat(messages, toolList, onDelta is null ? null : text =>
            {
                streamedText.Append(text);   // kept in case you press Stop
                return onDelta(text);
            }, cancel, options: options);
            contextTokens ??= reply.InputTokens;
            ownInputTokens += reply.InputTokens;
            ownOutputTokens += reply.OutputTokens;

            if (reply.ToolCalls.Count == 0)
            {
                if (reply.Text.Length > 0)
                    return reply.Text;
                string empty = newImage is not null ? "Here's your image." : "Sorry, I didn't come up with a reply. Could you try again?";
                if (onDelta is not null) await onDelta(empty);
                return empty;
            }

            // She called tools: hand her the call back, run each one (only allowed ones run, see RunTool),
            // and give her the results to answer from.
            messages.Add(ToolCallMessage(reply.Text, reply.ToolCalls));
            foreach (OllamaToolCall call in reply.ToolCalls)
            {
                string result;
                bool ran = true;   // false = nothing happened, so it isn't listed under her reply
                if (!tools.Any(t => t.FunctionName == call.Name))
                    (result, ran) = ($"Unknown tool: {call.Name}", false);
                else if (paidTools.Refusal(call.Name) is string refused)
                    (result, ran) = (refused, false);
                else
                    result = await RunToolSafely(call.Name, call.Arguments, memoryTools);
                AddToolResult(messages, call.Name, result);
                if (ran)
                    await Trace(ToolTrace.Describe(call.Name, call.Arguments));
            }
        }

        string stuck = "Sorry, I got stuck thinking about that. Could you try again?";
        if (onDelta is not null) await onDelta(stuck);
        return stuck;
    }

    // Her tool calls, as a message for Ollama.
    private static System.Text.Json.Nodes.JsonObject ToolCallMessage(string text, IEnumerable<OllamaToolCall> calls)
    {
        var message = OllamaChat.Message("assistant", text);
        message["tool_calls"] = new System.Text.Json.Nodes.JsonArray(calls.Select(c =>
            (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
            {
                ["function"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["name"] = c.Name,
                    ["arguments"] = System.Text.Json.Nodes.JsonNode.Parse(c.Arguments.ToString()),
                },
            }).ToArray());
        return message;
    }

    // Logs the first line of a tool's result, and gives her all of it.
    private void AddToolResult(List<System.Text.Json.Nodes.JsonObject> messages, string tool, string result)
    {
        logger.LogInformation("Tool {Tool} → {Result}", tool, result.Split('\n')[0]);
        var output = OllamaChat.Message("tool", result);
        output["tool_name"] = tool;
        messages.Add(output);
    }

    // A small model can get a tool's arguments wrong (a missing field, text where a number goes).
    // OpenAI's strict mode prevents that; here she gets the problem back as the tool result and can try again.
    private async Task<string> RunToolSafely(string name, BinaryData arguments, bool normalChat)
    {
        try { return await RunTool(name, arguments, normalChat); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            logger.LogWarning("Tool {Tool} got arguments it couldn't use: {Arguments}", name, arguments);
            return $"That didn't work: the arguments for {name} were wrong ({ex.Message}). Check the tool's fields and try again.";
        }
    }

    // Forgetting and erasing can't be undone, so they wait for your click on an approval card in the chat
    // (her own model has called forget_memory when nobody asked: "I'm going to delete the database").
    // Returns a refusal for her to read, or null when it may go ahead.
    private async Task<string?> ConfirmDestructive(string name, BinaryData arguments)
    {
        string? fact = null;
        if (name == MemoryTools.ForgetName)
        {
            using JsonDocument args = JsonDocument.Parse(arguments);
            if (!args.RootElement.TryGetProperty("id", out var id) || !id.TryGetInt32(out int factId)
                || await db.Memories.FindAsync(factId) is not Memory memory)
                return null;   // no such fact: the tool itself says so, and nothing is deleted
            fact = memory.Fact;
        }
        if (DestructiveCard(name, arguments, fact) is not var (title, detail))
            return null;
        if (onEvent is null)
            return "Forgetting or erasing needs the user's approval, which only works in the live chat. Nothing was changed.";

        var (cardId, answer) = approvals.Ask(cancel);
        await ShowAndRecord(JsonSerializer.SerializeToElement(new { type = "approval", id = cardId, title, detail }, WebJson));
        bool approved = await answer;
        await ShowAndRecord(JsonSerializer.SerializeToElement(new { type = "approval_done", id = cardId, approved }, WebJson));
        return approved ? null : "The user declined. Nothing was forgotten or erased.";
    }

    // The approval card for a forget / erase call, or null if this tool doesn't need one.
    // fact: the saved fact forget_memory would remove (looked up by its id).
    public static (string Title, string Detail)? DestructiveCard(string name, BinaryData arguments, string? fact)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        JsonElement args = json.RootElement;
        const string permanent = "This can't be undone.";
        if (name == MemoryTools.ForgetName && fact is not null)
        {
            bool erase = args.TryGetProperty("erase", out var e) && e.ValueKind == JsonValueKind.True;
            return erase
                ? ("Let A.L.I.C.E. erase this memory everywhere?",
                   $"\"{fact}\"\n\nIt's also erased from your past messages and summaries. {permanent}")
                : ("Let A.L.I.C.E. forget this memory?", $"\"{fact}\"\n\n{permanent}");
        }
        if (name == HistoryTools.EraseName)
        {
            string what = args.TryGetProperty("information", out var i) ? i.GetString() ?? "" : "";
            return ("Let A.L.I.C.E. erase this from your chat history?",
                    $"\"{what}\"\n\nThe words that reveal it are replaced with [erased] in your past messages and summaries. {permanent}");
        }
        return null;
    }

    // Runs one of OUR tools (the "function calling" ones in MemoryTools.cs and HistoryTools.cs).
    // Only these can run; anything else is refused, whatever the model asks for.
    // Web search and image generation never come here: OpenAI runs those itself, or (her own model) PaidToolSession.
    private async Task<string> RunTool(string name, BinaryData arguments, bool normalChat)
    {
        if (normalChat && await ConfirmDestructive(name, arguments) is string refused)
            return refused;
        return await RunAllowedTool(name, arguments, normalChat);
    }

    private async Task<string> RunAllowedTool(string name, BinaryData arguments, bool normalChat) =>
        (name, normalChat) switch
        {
            // facts (Memories table)
            (MemoryTools.Name, true) => await memory.Save(arguments),
            (MemoryTools.UpdateName, true) => await memory.Update(arguments),
            (MemoryTools.ForgetName, true) => await memory.Forget(arguments),
            // past chats (Messages table)
            (HistoryTools.SearchName, _) => await history.Search(arguments, visibleIds),
            (HistoryTools.EraseName, true) => await memory.EraseHistory(arguments),
            // her own project files (read-only, see Services/SelfFiles.cs)
            (SelfFileTools.Name, _) => selfFiles.Run(arguments),
            // coding (Claude, see Services/ClaudeAgent.cs)
            (ClaudeTools.Name, true) => await AskClaude(arguments),
            // second opinion (Claude, see Services/ClaudeCritic.cs)
            (ConsultTools.Name, _) when secondOpinion != "off" => await ConsultClaude(arguments),
            _ => $"Unknown tool: {name}",
        };

    // ask_claude: you approve the task, then Claude works on ALICE's code while its progress and
    // approval cards (every edit and command) appear live in the chat. Its report goes back to ALICE.
    private async Task<string> AskClaude(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        string task = (json.RootElement.GetProperty("task").GetString() ?? "").Trim();
        // Continue this chat's previous Claude task unless ALICE asked for a fresh start.
        bool newSession = json.RootElement.GetProperty("new_session").GetBoolean();
        // Plan first: Claude shows a plan to approve before it changes anything (older calls may not send it).
        bool planFirst = json.RootElement.TryGetProperty("plan_first", out var pf) && pf.GetBoolean();
        string? resume = newSession ? null : currentConversation?.ClaudeSessionId;
        if (task.Length == 0)
            return "No task was given.";
        if (onEvent is null)
            return "Claude can only be used in the live (streaming) chat.";
        if (!await claude.IsRunning())
            return "Claude's worker isn't running right now (the server log says why). Tell the user.";

        // 1. Nothing happens until you approve the task itself. A web page or a stored message can't
        //    start Claude on its own: only your click on this card can.
        var (id, answer) = approvals.Ask(cancel);
        await ShowAndRecord(JsonSerializer.SerializeToElement(new { type = "approval", id, title = "Let Claude work on A.L.I.C.E.'s code?", detail = task }, WebJson));
        bool approved = await answer;
        await ShowAndRecord(JsonSerializer.SerializeToElement(new { type = "approval_done", id, approved }, WebJson));
        if (!approved)
            return "The user declined to start this Claude task. Nothing was changed.";

        // 2. Claude works. Its progress lines and approval cards are passed straight to the chat.
        try
        {
            // What the user typed on plan cards ("Suggest changes"). ALICE doesn't see the cards, so she's told,
            // or she'd think the changes Claude made from it were unrequested.
            var planFeedback = new List<string>();
            Task ShowAndNotePlanFeedback(JsonElement e)
            {
                if (e.GetProperty("type").GetString() == "approval_done"
                    && e.TryGetProperty("feedback", out var f) && f.ValueKind == JsonValueKind.String)
                    planFeedback.Add(f.GetString()!);
                return ShowAndRecord(e);
            }

            AgentResult result = await claude.RunTask(task, resume, planFirst, ShowAndNotePlanFeedback, cancel);
            claudeCost += result.CostUsd;
            if (currentConversation is not null && result.SessionId is not null)
                currentConversation.ClaudeSessionId = result.SessionId;   // saved with the reply, for next time
            logger.LogInformation("Claude finished in {Turns} turn(s), about ${Cost:0.00}.", result.Turns, result.CostUsd);

            string report = result.Report.Length > 12_000 ? result.Report[..12_000] + "\n…(report cut short)" : result.Report;
            string plans = planFeedback.Count == 0 ? "" :
                "While planning, the user asked Claude to change its plan (these changes WERE requested by the user):\n" +
                string.Join("\n", planFeedback.Select(f => "- " + f)) + "\n";
            return $"Claude finished{(result.IsError ? " with a problem" : "")} after {result.Turns} step(s), costing about ${result.CostUsd:0.00}.\n" +
                   plans +
                   $"Claude's report (show it to the user, including code exactly as written):\n{report}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Claude task failed.");
            return $"Claude's task failed: {ex.Message}";
        }
    }

    // consult_claude: Claude checks ALICE's draft. Any addition or disagreement is shown to you on a
    // "Claude adds" card (and saved with the reply); ALICE gets Claude's full answer to weigh.
    private async Task<string> ConsultClaude(BinaryData arguments)
    {
        if (consulted)
            return "You already asked Claude about this message. Give your answer now.";
        consulted = true;

        using JsonDocument json = JsonDocument.Parse(arguments);
        string Get(string name) => (json.RootElement.GetProperty(name).GetString() ?? "").Trim();
        var request = new CritiqueRequest(consultContext, Get("question"), Get("draft"), Get("reason"));
        if (request.Draft.Length == 0)
            return "No draft was given. Write your intended answer as the draft.";

        CritiqueResult? result = await critic.Review(request, cancel);
        if (result is null)
            return "Claude couldn't give a second opinion right now. Answer on your own; mention it only if the user asked for Claude's view.";

        claudeCost += result.CostUsd;
        Critique c = result.Critique;
        consultVerdict = c.Verdict;
        if (c.ShouldShow)
            await ShowAndRecord(JsonSerializer.SerializeToElement(new
            {
                type = "second_opinion",
                verdict = c.Verdict,
                note = c.Note,
                points = c.Points.Select(p => new { p.Claim, p.Issue, p.Severity, p.HowToCheck }),
            }, WebJson));

        return SecondOpinionForAlice(c);
    }

    // What ALICE reads back from consult_claude.
    public static string SecondOpinionForAlice(Critique c)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine($"Claude's verdict: {c.Verdict}.");
        text.AppendLine($"Claude's own short answer: {c.OwnAnswer}");
        foreach (CritiquePoint p in c.Points)
            text.AppendLine($"- [{p.Severity}] {p.Claim}: {p.Issue} (how to check: {p.HowToCheck})");
        text.AppendLine(c.ShouldShow
            ? $"The user sees this note from Claude under your reply: \"{c.Note}\"\n" +
              "Weigh it honestly: improve your answer where Claude is right, check disputed facts with a web search when you can, " +
              "and if you still disagree, say briefly why."
            : "Claude agrees. Give your answer.");
        return text.ToString();
    }

    // Claude's context for a second opinion: the same reference data ALICE has, plus the newest messages.
    private const int ConsultMessages = 8;

    public static string ConsultContext(string referenceData, IEnumerable<HistoryItem> messages)
    {
        var lines = messages.TakeLast(ConsultMessages)
            .Select(m => $"{(m.Role == "alice" ? "ALICE" : "User")}: {ReferenceData.Clean(m.Text)}");
        return referenceData + "\n\n<conversation>\n" + string.Join("\n\n", lines) + "\n</conversation>";
    }

    // ---------- attachments ----------

    // Messages from the newest this-many that send their attached files to OpenAI (older ones: names only).
    private const int AttachmentsSentForLast = 6;

    // Where copies of your attachments are saved so Claude can open them (inside the ALICE folder, not in git).
    public const string UploadsFolder = ".alice-uploads";

    private string UploadPath(Attachment a) => Path.Combine(UploadsFolder, $"{a.Id}-{AttachmentRules.SafeFileName(a.FileName)}");

    // Turns the browser's base64 text into attachments, after checking type, size and count.
    private static List<Attachment> DecodeAttachments(List<AttachmentUpload>? uploads)
    {
        if (uploads is null || uploads.Count == 0)
            return [];
        var decoded = new List<Attachment>();
        foreach (AttachmentUpload u in uploads)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(u.Base64); }
            catch (FormatException) { throw new AttachmentRejectedException($"\"{u.Name}\" couldn't be read."); }
            decoded.Add(new Attachment { FileName = u.Name, ContentType = u.ContentType, Data = bytes });
        }
        string? problem = AttachmentRules.Check(decoded.Select(a => (a.FileName, a.ContentType, a.Data.Length)).ToList());
        return problem is null ? decoded : throw new AttachmentRejectedException(problem);
    }

    // Writes copies to <ALICE>/.alice-uploads/ so ALICE can point Claude at them ("make it look like this").
    private void SaveForClaude(List<Attachment> uploads)
    {
        if (uploads.Count == 0) return;
        string folder = Path.Combine(Workspace, UploadsFolder);
        Directory.CreateDirectory(folder);
        foreach (Attachment a in uploads)
            File.WriteAllBytes(Path.Combine(Workspace, UploadPath(a)), a.Data);
    }

    // One of your messages as OpenAI input: the text, plus each attachment the way ALICE can read it.
    // files = sent in full; mentioned = older attachments, named only.
    private ResponseItem UserItem(string text, List<Attachment> files, List<Attachment> mentioned, bool canUseClaude)
    {
        if (files.Count == 0 && mentioned.Count == 0)
            return ResponseItem.CreateUserMessageItem(text);

        var parts = new List<ResponseContentPart>();
        var notes = new List<string>();
        foreach (Attachment a in files)
        {
            notes.Add(canUseClaude && a.Id > 0
                ? $"[Attached: {a.FileName} — saved for Claude at {UploadPath(a).Replace('\\', '/')}]"
                : $"[Attached: {a.FileName}]");
            switch (AttachmentRules.KindOf(a.FileName, a.ContentType))
            {
                case AttachmentKind.Image:
                    parts.Add(ResponseContentPart.CreateInputImagePart(BinaryData.FromBytes(a.Data, a.ContentType), null));
                    break;
                case AttachmentKind.Pdf:
                    parts.Add(ResponseContentPart.CreateInputFilePart(BinaryData.FromBytes(a.Data), "application/pdf", a.FileName));
                    break;
                case AttachmentKind.Text:
                    parts.Add(ResponseContentPart.CreateInputTextPart(
                        $"--- {a.FileName} ---\n{System.Text.Encoding.UTF8.GetString(a.Data)}\n--- end of {a.FileName} ---"));
                    break;
            }
        }
        foreach (Attachment a in mentioned)
            notes.Add($"[Earlier attachment: {a.FileName} (no longer shown){(canUseClaude ? $"; saved for Claude at {UploadPath(a).Replace('\\', '/')}" : "")}]");

        parts.Insert(0, ResponseContentPart.CreateInputTextPart(string.Join("\n", notes) + (text.Length > 0 ? "\n\n" + text : "")));
        return ResponseItem.CreateUserMessageItem(parts);
    }

    // The ALICE repository folder (ALICE.Server's parent).
    private string Workspace => Path.GetFullPath(Path.Combine(env.ContentRootPath, ".."));

    // Asks ALICE; if you press Stop (the browser closes the connection), everything in progress is
    // cancelled — OpenAI's request and any Claude task — and the reply becomes what was written so far.
    private async Task<string> AskAliceOrStopped(string instructions, List<ResponseItem> input, bool memoryTools,
        Func<string, Task>? onDelta)
    {
        try
        {
            string reply = await AskAlice(instructions, input, memoryTools, onDelta);
            return paidTools?.AddSources(reply) ?? reply;   // links to what her web searches used
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            stopped = true;
            logger.LogInformation("Stopped by the user.");
            string partial = streamedText.ToString().TrimEnd();
            if (partial.Length == 0)
                return StoppedMark;
            partial += "\n\n" + StoppedMark;
            return paidTools?.AddSources(partial) ?? partial;
        }
    }

    private const string StoppedMark = "*(stopped)*";

    // One line of the tool trace under her reply (see ToolTrace.cs): shown live and saved with the reply.
    private Task Trace(ToolTrace.Use use) =>
        ShowAndRecord(JsonSerializer.SerializeToElement(new { type = "tool_use", use.Tool, use.Label, use.Detail }, WebJson));

    // Sends a Claude event to the chat right now (when streaming), and keeps it to save with the reply.
    private Task ShowAndRecord(JsonElement e)
    {
        agentLog.Add(e);
        return onEvent is null ? Task.CompletedTask : onEvent(e);
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private async Task EmbedNow(params Message[] messages)
    {
        try
        {
            List<Pgvector.Vector> vectors = await embedder.Embed(messages.Select(m => m.Text).ToList());
            for (int i = 0; i < messages.Length; i++)
                messages[i].Embedding = vectors[i];
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Embedding new messages failed; the background job will retry.");
        }
    }

    // If this request was answered before, return that answer (null if it never got one).
    private async Task<ChatResponse?> FindAnswer(Message userMessage)
    {
        var reply = await db.Messages
            .Where(m => m.ConversationId == userMessage.ConversationId && m.Id > userMessage.Id
                        && (m.Role == "alice" || m.Role == Conversation.Dewey || m.Role == Conversation.Claude))
            .OrderBy(m => m.Id)
            .Select(m => new { m.Id, m.Role, m.Text, m.Model, ImageId = m.Image != null ? (int?)m.Image.Id : null })
            .FirstOrDefaultAsync();
        return reply is null ? null
            : new ChatResponse(userMessage.ConversationId, reply.Text, reply.ImageId is int i ? $"/api/images/{i}" : null, userMessage.Id,
                reply.Id, reply.Role == "alice" && reply.Model?.StartsWith(OwnModelPrefix) == true);
    }

    // Folds the oldest messages into the summary when the chat gets big (see ContextWindow for the rules).
    private async Task<List<Message>> FoldIfNeeded(Conversation conversation, List<Message> recent)
    {
        int? lastContextTokens = recent.LastOrDefault(m => m.Role == "alice")?.ContextTokens;
        int fold = ContextWindow.HowManyToFold(recent, lastContextTokens);
        if (fold == 0)
            return recent;

        var older = recent.Take(fold).ToList();
        try
        {
            conversation.Summary = await ai.Summarize(conversation.Summary, older);
            conversation.SummarizedUpToId = older[^1].Id;
            await db.SaveChangesAsync();
            return recent.Skip(fold).ToList();
        }
        catch (Exception ex)
        {
            // Summary failed: keep the old summary and bookmark (the next message retries),
            // but still only send the newest messages so this request stays small.
            logger.LogWarning(ex, "Summarizing conversation {Id} failed; will retry next message.", conversation.Id);
            await db.Entry(conversation).ReloadAsync();
            return recent.Skip(fold).ToList();
        }
    }

    // Use the start of the first message as the conversation's title.
    private static string MakeTitle(string message)
    {
        var text = message.Trim();
        return text.Length <= 50 ? text : text[..50] + "…";
    }
}
