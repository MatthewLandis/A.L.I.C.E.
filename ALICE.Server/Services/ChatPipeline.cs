using Microsoft.EntityFrameworkCore;
using OpenAI.Responses;
using ALICE.Server.Data;
using ALICE.Server.Prompts;
using ALICE.Server.Prompts.Personality;
using ALICE.Server.Prompts.Tools;

namespace ALICE.Server.Services;

// What Angular sends.
// - ConversationId: null for the first message of a new chat.
// - RequestId: a random Id per message, so a retried request isn't processed twice.
// - Temporary: true = nothing is saved and memory can't change; then History carries the chat so far
//   (because the server keeps nothing for temporary chats).
public record ChatRequest(
    int? ConversationId,
    string Message,
    string? RequestId = null,
    bool Temporary = false,
    List<HistoryItem>? History = null);

public record HistoryItem(string Role, string Text);

// What Angular gets back. ConversationId is null for temporary chats.
// ImageUrl is null unless ALICE created an image ("/api/images/4", or a data: URL in temporary chats).
public record ChatResponse(int? ConversationId, string Reply, string? ImageUrl);

public class ConversationNotFoundException(int id) : Exception($"Conversation {id} does not exist.");

// Everything that happens for one message, from saving it to saving ALICE's reply.
// Used by ChatController for both the normal endpoint and the streaming endpoint
// (onDelta = null means "don't stream").
public class ChatPipeline(
    AliceDbContext db, OpenAIService ai, MemoryService memory, HistoryService history,
    ConversationLocks locks, IEmbedder embedder, ILogger<ChatPipeline> logger)
{
    // Temporary chats only send this many earlier messages from the browser.
    private const int MaxTemporaryHistory = 20;

    // Her instructions never change between requests (no facts or summary in them),
    // which lets OpenAI cache them: cached input tokens are cheaper.
    private static readonly string Instructions = ALICEPersonality.EmotionalMatrix
        + "\n\n" + SelfKnowledge.Text
        + "\n\n" + ReferenceData.Rules
        + "\n\n" + WebSearchTools.Rules
        + "\n\n" + ImageTools.Rules;

    private const string TemporaryNote = """
        This is a TEMPORARY chat: nothing in it will be saved, and you cannot save, update, or forget facts here.
        If the user asks you to remember something, explain that temporary chats don't change your memory.
        """;

    // Filled in while ALICE answers.
    private Image? newImage;
    private int webSearches;
    private int? contextTokens;
    private List<int> visibleIds = [];

    public async Task<ChatResponse> Handle(ChatRequest request, Func<string, Task>? onDelta = null)
    {
        if (request.Temporary)
            return await HandleTemporary(request, onDelta);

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
            conversation = new Conversation { Title = MakeTitle(request.Message) };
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
            else
            {
                userMessage = new Message
                {
                    ConversationId = conversation.Id, Role = "user", Text = request.Message, RequestId = request.RequestId,
                };
                db.Messages.Add(userMessage);
                await db.SaveChangesAsync();
            }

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

            List<ResponseItem> input =
            [
                ResponseItem.CreateUserMessageItem(ReferenceData.Build(MemoryTools.Describe(memories), conversation.Summary)),
            ];
            foreach (var m in recent)
            {
                if (m.Role == "alice" && repliesWithImages.Contains(m.Id))
                    input.Add(ResponseItem.CreateAssistantMessageItem(m.Text + "\n[You created an image with this reply.]"));
                else if (m.Role == "alice" || m.Role == "memory")
                    input.Add(ResponseItem.CreateAssistantMessageItem(m.Text));   // her replies and her own memory notes
                else
                    input.Add(ResponseItem.CreateUserMessageItem(m.Text));
            }

            // 5. Ask OpenAI. Tools run along the way.
            string reply = await AskAlice(Instructions, input, memoryTools: true, onDelta);

            // 6. If she saved or changed facts that overlap others, tidy them (carefully).
            await memory.RunCleanupIfNeeded();

            // 7. Save memory notes, then her reply with its image, token usage and cost.
            decimal? cost = ai.EstimateCost(webSearches, newImage is null ? 0 : 1);
            foreach (string note in memory.Notes)
                db.Messages.Add(new Message { ConversationId = conversation.Id, Role = "memory", Text = "[memory] " + note });
            var aliceMessage = new Message
            {
                ConversationId = conversation.Id,
                Role = "alice",
                Text = reply,
                Image = newImage,
                InputTokens = ai.InputTokens,
                CachedTokens = ai.CachedTokens,
                OutputTokens = ai.OutputTokens,
                ReasoningTokens = ai.ReasoningTokens,
                ContextTokens = contextTokens,
                CostUsd = cost,
            };
            db.Messages.Add(aliceMessage);
            await db.SaveChangesAsync();
            ai.LogUsage(cost);

            // 8. Make both messages findable by meaning right away (if this fails, the background job catches up).
            await EmbedNow(userMessage, aliceMessage);

            string? imageUrl = newImage is null ? null : $"/api/images/{newImage.Id}";
            return new ChatResponse(conversation.Id, reply, imageUrl);
        }
    }

    // A temporary chat: ALICE can read her facts and search, but nothing is written to the database.
    private async Task<ChatResponse> HandleTemporary(ChatRequest request, Func<string, Task>? onDelta)
    {
        var memories = await db.Memories.OrderBy(m => m.Id).ToListAsync();
        List<ResponseItem> input =
        [
            ResponseItem.CreateUserMessageItem(ReferenceData.Build(MemoryTools.Describe(memories), null)),
        ];
        foreach (var item in (request.History ?? []).TakeLast(MaxTemporaryHistory))
        {
            if (item.Role == "alice")
                input.Add(ResponseItem.CreateAssistantMessageItem(item.Text));
            else
                input.Add(ResponseItem.CreateUserMessageItem(item.Text));
        }
        input.Add(ResponseItem.CreateUserMessageItem(request.Message));

        string reply = await AskAlice(Instructions + "\n\n" + TemporaryNote, input, memoryTools: false, onDelta);
        ai.LogUsage(ai.EstimateCost(webSearches, newImage is null ? 0 : 1));

        // The image isn't stored, so it's sent back inside the URL itself (a "data:" URL).
        string? imageUrl = newImage is null ? null
            : $"data:{newImage.ContentType};base64,{Convert.ToBase64String(newImage.Data)}";
        return new ChatResponse(null, reply, imageUrl);
    }

    private async Task<string> AskAlice(string instructions, List<ResponseItem> input, bool memoryTools, Func<string, Task>? onDelta)
    {
        CreateResponseOptions options = new()
        {
            Instructions = instructions,

            // The Responses API lets her think AND use tools together.
            ReasoningOptions = new() { ReasoningEffortLevel = ResponseReasoningEffortLevel.Medium },

            // OpenAI keeps no conversation state for us (OpenAIService sets that), so ask for her
            // (encrypted) reasoning back to hand it to her again during a tool round.
            IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent },
        };
        // Her tools (defined in Prompts/Tools/).
        // Run by OpenAI:
        options.Tools.Add(WebSearchTools.Tool);
        options.Tools.Add(ImageTools.Tool);
        // Run by our server (see RunTool). Temporary chats can't change stored data,
        // so they only get search_history.
        options.Tools.Add(HistoryTools.SearchDefinition);
        if (memoryTools)
        {
            options.Tools.Add(MemoryTools.Definition);
            options.Tools.Add(MemoryTools.UpdateDefinition);
            options.Tools.Add(MemoryTools.ForgetDefinition);
            options.Tools.Add(HistoryTools.EraseDefinition);
        }

        foreach (var item in input)
            options.InputItems.Add(item);

        // ALICE may call tools, then reply. Stop after a few rounds just in case.
        for (int round = 0; round < 6; round++)
        {
            ResponseResult response = onDelta is null
                ? await ai.RespondAsync(options)
                : await ai.RespondStreamingAsync(options, onDelta);

            // The first call's input size = how big the conversation really is (used for folding next time).
            contextTokens ??= response.Usage?.InputTokenCount;

            // Web searches cost extra, so count and log them.
            int searches = response.OutputItems.OfType<WebSearchCallResponseItem>().Count();
            if (searches > 0)
            {
                webSearches += searches;
                logger.LogInformation("ALICE searched the web {Count} time(s).", searches);
            }

            // Did she create an image? Keep it; it's saved to Postgres together with her reply.
            foreach (var image in response.OutputItems.OfType<ImageGenerationCallResponseItem>())
            {
                if (image.ImageResultBytes is not null)
                {
                    newImage = new Image { Data = image.ImageResultBytes.ToArray(), ContentType = ImageTools.ContentType };
                    logger.LogInformation("ALICE created an image ({Size:N0} bytes).", newImage.Data.Length);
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
                string result = await RunTool(call, memoryTools);
                logger.LogInformation("Tool {Tool} → {Result}", call.FunctionName, result.Split('\n')[0]);
                options.InputItems.Add(ResponseItem.CreateFunctionCallOutputItem(call.CallId, result));
            }
        }

        string stuck = "Sorry, I got stuck thinking about that. Could you try again?";
        if (onDelta is not null) await onDelta(stuck);
        return stuck;
    }

    // Runs one of OUR tools (the "function calling" ones in MemoryTools.cs and HistoryTools.cs).
    // Only these can run; anything else is refused, whatever the model asks for.
    // Web search and image generation never come here: OpenAI runs those itself.
    private async Task<string> RunTool(FunctionCallResponseItem call, bool normalChat) =>
        (call.FunctionName, normalChat) switch
        {
            // facts (Memories table)
            (MemoryTools.Name, true) => await memory.Save(call.FunctionArguments),
            (MemoryTools.UpdateName, true) => await memory.Update(call.FunctionArguments),
            (MemoryTools.ForgetName, true) => await memory.Forget(call.FunctionArguments),
            // past chats (Messages table)
            (HistoryTools.SearchName, _) => await history.Search(call.FunctionArguments, visibleIds),
            (HistoryTools.EraseName, true) => await memory.EraseHistory(call.FunctionArguments),
            _ => $"Unknown tool: {call.FunctionName}",
        };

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
            .Where(m => m.ConversationId == userMessage.ConversationId && m.Id > userMessage.Id && m.Role == "alice")
            .OrderBy(m => m.Id)
            .Select(m => new { m.Text, ImageId = m.Image != null ? (int?)m.Image.Id : null })
            .FirstOrDefaultAsync();
        return reply is null ? null
            : new ChatResponse(userMessage.ConversationId, reply.Text, reply.ImageId is int i ? $"/api/images/{i}" : null);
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
