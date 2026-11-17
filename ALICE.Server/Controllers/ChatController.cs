using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenAI.Responses;
using ALICE.Server.Data;
using ALICE.Server.Prompts;

namespace ALICE.Server.Controllers;

// ConversationId is null for the first message of a new chat.
public record ChatRequest(int? ConversationId, string Message);
// ImageUrl is null unless ALICE created an image with this reply.
public record ChatResponse(int ConversationId, string Reply, string? ImageUrl);

[ApiController]
[Route("api/chat")]
public class ChatController(
    ResponsesClient client, IConfiguration config, AliceDbContext db,
    ILogger<ChatController> logger) : ControllerBase
{
    // Which OpenAI model ALICE thinks with (appsettings.json → OpenAI:Model).
    private readonly string model = config["OpenAI:Model"]!;

    // ALICE reads the newest KeepRecent messages word for word.
    // Once more than FoldAt are unsummarized, the extras are folded into the summary.
    private const int KeepRecent = 20;
    private const int FoldAt = 30;

    // A memory is one short sentence; anything longer is refused.
    private const int MaxFactLength = 300;

    // Notes about memory changes made during this request, e.g. "Forgot memory [3]...".
    // They're saved into the conversation so ALICE can see later what she did.
    private readonly List<string> memoryNotes = [];

    // The image ALICE created during this request, if any (saved with her reply).
    private Image? newImage;

    [HttpPost]
    public async Task<ActionResult<ChatResponse>> Post(ChatRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return BadRequest("Message is required.");

        // 1. Find the conversation, or start a new one.
        Conversation? conversation;
        if (request.ConversationId is int id)
        {
            conversation = await db.Conversations.FindAsync(id);
            if (conversation is null)
                return NotFound($"Conversation {id} does not exist.");
        }
        else
        {
            conversation = new Conversation { Title = MakeTitle(request.Message) };
            db.Conversations.Add(conversation);
        }

        // 2. Save the user's message to memory.
        db.Messages.Add(new Message { Conversation = conversation, Role = "user", Text = request.Message });
        await db.SaveChangesAsync();

        // 3. Load ALICE's long-term memories, and the messages not yet in the summary.
        var memories = await db.Memories.OrderBy(m => m.Id).ToListAsync();
        var recent = await db.Messages
            .Where(m => m.ConversationId == conversation.Id && m.Id > conversation.SummarizedUpToId)
            .OrderBy(m => m.Id)
            .ToListAsync();

        // If too many have piled up, fold the oldest into the summary and keep the newest.
        if (recent.Count > FoldAt)
        {
            var older = recent.Take(recent.Count - KeepRecent).ToList();

            // Don't split a question from its answer: end the fold on one of ALICE's replies
            // (not on your message or a memory note that belongs to the next reply).
            while (older.Count > 0 && older[^1].Role != "alice")
                older.RemoveAt(older.Count - 1);

            if (older.Count > 0)
            {
                try
                {
                    conversation.Summary = await Summarize(conversation.Summary, older);
                    conversation.SummarizedUpToId = older[^1].Id;
                    await db.SaveChangesAsync();
                    recent = recent.Skip(older.Count).ToList();
                }
                catch (Exception ex)
                {
                    // Summary failed: keep the old summary and bookmark (the next message retries),
                    // but still only send the newest messages so this request stays small.
                    logger.LogWarning(ex, "Summarizing conversation {Id} failed; will retry next message.", conversation.Id);
                    await db.Entry(conversation).ReloadAsync();
                    recent = recent.TakeLast(KeepRecent).ToList();
                }
            }
        }

        // 4. Personality + long-term memories + summary first, then the recent messages.
        string instructions = ALICEPersonality.EmotionalMatrix
            + "\n\n" + SelfKnowledge.Text
            + "\n\n" + WebSearchTools.Rules
            + "\n\n" + ImageTools.Rules
            + "\n\n" + MemoryTools.Describe(memories);
        if (!string.IsNullOrWhiteSpace(conversation.Summary))
            instructions += "\n\nSummary of earlier in this conversation:\n" + conversation.Summary;

        // In the Responses API, each message is an "item" in the input list.
        // Which of these replies came with an image? (Only the Ids; the image bytes stay in the database.)
        var repliesWithImages = await db.Images
            .Where(i => i.Message.ConversationId == conversation.Id)
            .Select(i => i.MessageId)
            .ToListAsync();

        List<ResponseItem> input = [];
        foreach (var m in recent)
        {
            if (m.Role == "alice" && repliesWithImages.Contains(m.Id))
                input.Add(ResponseItem.CreateAssistantMessageItem(m.Text + "\n[You created an image with this reply.]"));
            else if (m.Role == "alice")
                input.Add(ResponseItem.CreateAssistantMessageItem(m.Text));
            else if (m.Role == "memory")
                input.Add(ResponseItem.CreateDeveloperMessageItem(m.Text));   // a note from the system, not from you
            else
                input.Add(ResponseItem.CreateUserMessageItem(m.Text));
        }

        // 5. Ask OpenAI. If ALICE calls a memory tool, run it and let her continue.
        string reply = await AskAlice(instructions, input);

        // 6. Save any memory notes, then ALICE's reply (in that order, so the notes come first).
        foreach (string note in memoryNotes)
            db.Messages.Add(new Message { ConversationId = conversation.Id, Role = "memory", Text = "[memory] " + note });
        // If she made an image, attaching it here saves both rows in one go:
        // INSERT the message, then INSERT the image with that message's Id.
        db.Messages.Add(new Message { ConversationId = conversation.Id, Role = "alice", Text = reply, Image = newImage });
        await db.SaveChangesAsync();

        string? imageUrl = newImage is null ? null : $"/api/images/{newImage.Id}";
        return Ok(new ChatResponse(conversation.Id, reply, imageUrl));
    }

    private async Task<string> AskAlice(string instructions, List<ResponseItem> input)
    {
        CreateResponseOptions options = new()
        {
            Model = model,
            Instructions = instructions,

            // The Responses API lets her think AND use tools together.
            ReasoningOptions = new() { ReasoningEffortLevel = ResponseReasoningEffortLevel.Medium },
            Tools =
            {
                MemoryTools.Definition, MemoryTools.UpdateDefinition, MemoryTools.ForgetDefinition, // run by our server
                WebSearchTools.Tool, ImageTools.Tool,                                                  // run by OpenAI
            },

            // Don't keep a copy on OpenAI's servers; Postgres is ALICE's memory.
            // Because nothing is stored there, ask for her (encrypted) reasoning back
            // so we can hand it to her again during a tool round.
            StoredOutputEnabled = false,
            IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent },
        };
        foreach (var item in input)
            options.InputItems.Add(item);

        // ALICE may call tools, then reply. Stop after a few rounds just in case.
        for (int round = 0; round < 5; round++)
        {
            ResponseResult response = await client.CreateResponseAsync(options);

            // Web searches cost extra, so log them.
            int searches = response.OutputItems.OfType<WebSearchCallResponseItem>().Count();
            if (searches > 0)
                logger.LogInformation("ALICE searched the web {Count} time(s).", searches);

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
                    text = newImage is not null ? "Here's your image." : "Sorry, I didn't come up with a reply. Could you try again?";
                return text;
            }

            // She wants to use a tool. Give back everything she produced (reasoning + tool calls),
            // run each call, and add its result, matched by CallId.
            foreach (var item in response.OutputItems)
                options.InputItems.Add(item);

            foreach (var call in calls)
            {
                string result = call.FunctionName switch
                {
                    MemoryTools.Name => await SaveMemory(call.FunctionArguments),
                    MemoryTools.UpdateName => await UpdateMemory(call.FunctionArguments),
                    MemoryTools.ForgetName => await ForgetMemory(call.FunctionArguments),
                    _ => $"Unknown tool: {call.FunctionName}",
                };
                options.InputItems.Add(ResponseItem.CreateFunctionCallOutputItem(call.CallId, result));
            }
        }

        return "Sorry, I got stuck thinking about that. Could you try again?";
    }

    private async Task<string> SaveMemory(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        string? fact = json.RootElement.TryGetProperty("fact", out var value) ? value.GetString() : null;

        if (string.IsNullOrWhiteSpace(fact))
            return "Nothing saved: the fact was empty.";
        if (fact.Trim().Length > MaxFactLength)
            return $"Nothing saved: a fact must be one short sentence (at most {MaxFactLength} characters).";

        // Already remembered? Then don't save it twice (this also makes retries safe).
        Memory? existing = await FindSameFact(fact);
        if (existing is not null)
            return $"Already remembered as [{existing.Id}]. Nothing new saved.";

        db.Memories.Add(new Memory { Fact = fact.Trim() });
        await db.SaveChangesAsync();
        memoryNotes.Add($"Saved memory: \"{fact.Trim()}\"");
        return "Saved.";
    }

    private async Task<string> UpdateMemory(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        var root = json.RootElement;
        int id = root.TryGetProperty("id", out var idValue) && idValue.TryGetInt32(out int n) ? n : 0;
        string? fact = root.TryGetProperty("fact", out var factValue) ? factValue.GetString() : null;

        if (string.IsNullOrWhiteSpace(fact))
            return "Nothing updated: the fact was empty.";
        if (fact.Trim().Length > MaxFactLength)
            return $"Nothing updated: a fact must be one short sentence (at most {MaxFactLength} characters).";

        Memory? memory = await db.Memories.FindAsync(id);
        if (memory is null)
            return $"Nothing updated: there is no memory [{id}].";

        // Would this turn it into a copy of a DIFFERENT fact? Then suggest forgetting this one instead.
        Memory? existing = await FindSameFact(fact);
        if (existing is not null && existing.Id != id)
            return $"Nothing updated: that is already remembered as [{existing.Id}]. Use forget_memory on [{id}] if it is a duplicate.";

        memory.Fact = fact.Trim();
        await db.SaveChangesAsync();
        memoryNotes.Add($"Updated memory [{id}] to: \"{fact.Trim()}\"");
        return "Updated.";
    }

    // Finds a memory with the same wording, ignoring upper/lower case, extra spaces and a final period.
    // e.g. "User likes rocks." and "user  likes rocks" count as the same fact.
    private async Task<Memory?> FindSameFact(string fact)
    {
        string wanted = Normalize(fact);
        var all = await db.Memories.ToListAsync();   // SELECT * FROM "Memories"
        return all.FirstOrDefault(m => Normalize(m.Fact) == wanted);
    }

    private static string Normalize(string text) =>
        string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .TrimEnd('.', '!')
            .ToLowerInvariant();

    private async Task<string> ForgetMemory(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        int id = json.RootElement.TryGetProperty("id", out var idValue) && idValue.TryGetInt32(out int n) ? n : 0;

        Memory? memory = await db.Memories.FindAsync(id);
        if (memory is null)
            return $"Nothing forgotten: there is no memory [{id}].";

        db.Memories.Remove(memory);
        await db.SaveChangesAsync();
        // On purpose, the note does NOT repeat what was forgotten.
        memoryNotes.Add($"Forgot memory [{id}]. Do not bring up what it said again.");
        return "Forgotten.";
    }

    // Ask OpenAI to merge the old summary with some older messages into one new summary.
    private async Task<string> Summarize(string? summary, List<Message> older)
    {
        string transcript = string.Join("\n", older.Select(m => $"{m.Role}: {m.Text}"));
        string input = $"Current summary:\n{summary ?? "(empty)"}\n\nOlder messages:\n{transcript}";

        CreateResponseOptions options = new()
        {
            Model = model,
            Instructions = SummaryPrompt.Instructions,
            InputItems = { ResponseItem.CreateUserMessageItem(input) },
            ReasoningOptions = new() { ReasoningEffortLevel = ResponseReasoningEffortLevel.Low },
            StoredOutputEnabled = false,
        };

        ResponseResult response = await client.CreateResponseAsync(options);
        return response.GetOutputText();
    }

    // Use the start of the first message as the conversation's title.
    private static string MakeTitle(string message)
    {
        var text = message.Trim();
        return text.Length <= 50 ? text : text[..50] + "…";
    }
}
