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
// Used by ChatController (onDelta = null means "don't stream").
public class ChatPipeline(
    AliceDbContext db, OpenAIService ai, MemoryService memory, HistoryService history,
    ConversationLocks locks, ClaudeAgentClient claude, ApprovalBroker approvals,
    Callosum callosum, SelfFiles selfFiles, OllamaChat ownModel, DeweyChat dewey, DeweyInspector inspector, AgentSettings agentSettings,
    IOpenAITools openAITools, IPaidToolUsage paidToolUsage, PaidToolChooser toolChooser,
    IWebHostEnvironment env, ILogger<ChatPipeline> logger)
{
    // Temporary chats only send this many earlier messages from the browser.
    private const int MaxTemporaryHistory = 20;

    // Her instructions: core.md + self.md plus her tool rules (see Brain/Identity/Callosum.cs).
    // They don't change between requests: facts and summaries are sent separately.
    private string Instructions => callosum.Build();

    private const string TemporaryNote = """
        This is a TEMPORARY chat: nothing in it will be saved, and you cannot save, update, or forget facts here.
        If the user asks you to remember something, explain that temporary chats don't change your memory.
        """;

    // Filled in while ALICE answers.
    private Image? newImage;
    private int? contextTokens;
    private List<HistoryItem> chatSoFar = [];   // your messages and hers, for choosing a paid tool (PaidToolChooser.cs)
    private PaidToolSession? paidTools;   // her web searches and images (null until she starts answering)
    private int ownInputTokens, ownOutputTokens;   // her own model's tokens (free)
    private List<int> visibleIds = [];

    // Set by Handle: where live events go, and the "user left" signal (stops Claude too).
    private Func<object, Task>? onEvent;
    private readonly System.Text.StringBuilder streamedText = new();   // ALICE's words so far (for Stop)
    private bool stopped;                        // true after you pressed Stop
    private CancellationToken cancel;
    private readonly List<JsonElement> agentLog = [];   // cards, tools used and Claude's progress, saved on the reply

    // onDelta: receives each piece of ALICE's reply text (streaming).
    // onEvent: receives other live events for the chat, like Claude's progress and approval cards.
    public async Task<ChatResponse> Handle(ChatRequest request, Func<string, Task>? onDelta = null,
        Func<object, Task>? onEvent = null, CancellationToken cancel = default)
    {
        this.onEvent = onEvent;
        this.cancel = cancel;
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
                if (conversation.Agent == Conversation.Claude)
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
                // only what's needed below: the search data (embeddings) alone is about 6 KB per message
                .Select(m => new Message { Id = m.Id, Role = m.Role, Text = m.Text, ContextTokens = m.ContextTokens })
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
                        olderFiles.Where(f => f.MessageId == m.Id).ToList()));
            }

            // 5. Ask her own model. Tools run along the way.
            string reply = await AskAliceOrStopped(Instructions, input, memoryTools: true, onDelta);

            // 6. If she saved or changed facts that overlap others, tidy them (carefully).
            if (!stopped)
                await memory.RunCleanupIfNeeded();   // (skipped after Stop: no more AI calls)

            // 7. Save memory notes, then her reply with its image, token usage and cost.
            // The cost is OpenAI's background work (like summaries and clean-up): her own model is free, and what
            // her web searches and images cost is in PaidToolUses instead.
            decimal? cost = ai.EstimateCost();
            foreach (string note in memory.Notes)
                db.Messages.Add(new Message { ConversationId = conversation.Id, Role = "memory", Text = "[memory] " + note });
            var aliceMessage = new Message
            {
                ConversationId = conversation.Id,
                Role = "alice",
                Text = reply,
                Model = OwnModelPrefix + ownModel.Model,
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

            // (EmbeddingBackfill makes both messages findable by meaning within about 5 minutes, so you don't
            // wait for it here. Keyword search finds them right away.)
            string? imageUrl = newImage is null ? null : $"/api/images/{newImage.Id}";
            return new ChatResponse(conversation.Id, reply, imageUrl, userMessage.Id, aliceMessage.Id, OwnModel: true);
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

    // A chat with Claude: your message goes to the coding agent as a task, continuing this chat's Claude
    // session, so Claude remembers the conversation. Its progress and approval cards stream into the reply,
    // and every edit and command still needs your OK.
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

    // Which model wrote a reply, saved on it: "ollama:alice:stage2" (her own). Old replies may say "openai:…".
    public const string OwnModelPrefix = "ollama:";

    // The example exchanges from self.md, sent as a short practice conversation right after her reference data,
    // so the real conversation starts with her voice already set (see PracticeExamples).
    // They are never saved and the journal never sees them.
    public const string VoiceExamplesNote =
        "Before the real conversation: a few practice exchanges that show your voice. They never happened; " +
        "don't mention or refer to them. The real conversation starts after them.";

    // The section of self.md (or dewey.md) the examples come from.
    public const string ExamplesHeading = "## How you sound";

    // The examples in that section, as (what the user says, the reply) pairs.
    public static List<(string User, string Reply)> PracticeExamples(string text, string speaker = "ALICE")
    {
        string[] parts = text.ReplaceLineEndings("\n").Split(ExamplesHeading, 2);
        if (parts.Length < 2)
            return [];

        return parts[1].Split("\n## ")[0].Split("\nUser:").Skip(1)
            .Select(example => example.Split($"\n{speaker}:", 2))
            .Where(lines => lines.Length == 2)
            .Select(lines => (lines[0].Trim(), lines[1].Trim()))
            .ToList();
    }

    private void AddVoiceExamples(List<ResponseItem> input)
    {
        var examples = PracticeExamples(callosum.Self);
        if (examples.Count == 0 || !ownModel.SendIdentity)   // SendIdentity off: voice from training only
            return;
        input.Add(ResponseItem.CreateUserMessageItem(VoiceExamplesNote));
        foreach (var (user, reply) in examples)
        {
            input.Add(ResponseItem.CreateUserMessageItem(user));
            input.Add(ResponseItem.CreateAssistantMessageItem(reply));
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
        input.Add(UserItem(request.Message, uploads, []));   // attachments: this message only, never saved

        string reply = await AskAliceOrStopped(Instructions + "\n\n" + TemporaryNote, input, memoryTools: false, onDelta);

        // The image isn't stored, so it's sent back inside the URL itself (a "data:" URL).
        string? imageUrl = newImage is null ? null
            : $"data:{newImage.ContentType};base64,{Convert.ToBase64String(newImage.Data)}";
        return new ChatResponse(null, reply, imageUrl);
    }

    // Her own model (Ollama, see OllamaChat.cs). Our server runs the tools she calls (see RunTool).
    // Temporary chats can't change stored data, so there she can only search past chats and read her files.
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
    // She gets the problem back as the tool result and can try again.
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
    // Web search and image generation never come here: PaidToolSession handles those.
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
            _ => $"Unknown tool: {name}",
        };

    // ---------- attachments ----------

    // Only the newest this-many messages include their attached files (older ones: names only).
    private const int AttachmentsSentForLast = 6;

    // Where copies of attachments from Claude chats are saved so Claude can open them (inside the ALICE folder, not in git).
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

    // Writes copies to <ALICE>/.alice-uploads/ so Claude can open them ("make it look like this").
    private void SaveForClaude(List<Attachment> uploads)
    {
        if (uploads.Count == 0) return;
        string folder = Path.Combine(Workspace, UploadsFolder);
        Directory.CreateDirectory(folder);
        foreach (Attachment a in uploads)
            File.WriteAllBytes(Path.Combine(Workspace, UploadPath(a)), a.Data);
    }

    // One of your messages with its attachments. Her model only reads text files: OllamaChat.FromResponseItems
    // turns pictures and PDFs into a short note. files = included; mentioned = older attachments, named only.
    private static ResponseItem UserItem(string text, List<Attachment> files, List<Attachment> mentioned)
    {
        if (files.Count == 0 && mentioned.Count == 0)
            return ResponseItem.CreateUserMessageItem(text);

        var parts = new List<ResponseContentPart>();
        var notes = new List<string>();
        foreach (Attachment a in files)
        {
            notes.Add($"[Attached: {a.FileName}]");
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
            notes.Add($"[Earlier attachment: {a.FileName} (no longer shown)]");

        parts.Insert(0, ResponseContentPart.CreateInputTextPart(string.Join("\n", notes) + (text.Length > 0 ? "\n\n" + text : "")));
        return ResponseItem.CreateUserMessageItem(parts);
    }

    // The ALICE repository folder (ALICE.Server's parent).
    private string Workspace => Path.GetFullPath(Path.Combine(env.ContentRootPath, ".."));

    // Asks ALICE; if you press Stop (the browser closes the connection), everything in progress is
    // cancelled, and the reply becomes what was written so far.
    private async Task<string> AskAliceOrStopped(string instructions, List<ResponseItem> input, bool memoryTools,
        Func<string, Task>? onDelta)
    {
        try
        {
            string reply = await AskOwnModel(instructions, input, memoryTools, onDelta);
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
