using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenAI.Chat;
using ALICE.Server.Data;
using ALICE.Server.Prompts;

namespace ALICE.Server.Controllers;

// ConversationId is null for the first message of a new chat.
public record ChatRequest(int? ConversationId, string Message);
public record ChatResponse(int ConversationId, string Reply);

[ApiController]
[Route("api/chat")]
public class ChatController(ChatClient client, AliceDbContext db, ILogger<ChatController> logger) : ControllerBase
{
    // ALICE reads the newest KeepRecent messages word for word.
    // Once more than FoldAt are unsummarized, the extras are folded into the summary.
    private const int KeepRecent = 20;
    private const int FoldAt = 30;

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

            // Don't split a question from its answer: end the fold on one of ALICE's replies.
            if (older[^1].Role == "user")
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
        string instructions = ALICEPersonality.EmotionalMatrix + "\n\n" + MemoryTool.Describe(memories);
        if (!string.IsNullOrWhiteSpace(conversation.Summary))
            instructions += "\n\nSummary of earlier in this conversation:\n" + conversation.Summary;

        List<ChatMessage> messages = [new SystemChatMessage(instructions)];
        foreach (var m in recent)
        {
            if (m.Role == "alice")
                messages.Add(new AssistantChatMessage(m.Text));
            else
                messages.Add(new UserChatMessage(m.Text));
        }

        // 5. Ask OpenAI. If ALICE calls save_memory, save the fact and let her continue.
        string reply = await AskAlice(messages);

        // 6. Save ALICE's reply to memory.
        db.Messages.Add(new Message { ConversationId = conversation.Id, Role = "alice", Text = reply });
        await db.SaveChangesAsync();

        return Ok(new ChatResponse(conversation.Id, reply));
    }

    private async Task<string> AskAlice(List<ChatMessage> messages)
    {
        // gpt-6-luna only allows tools on this API when reasoning is turned off.
        // (The SDK marks this setting as experimental, hence the pragma.)
#pragma warning disable OPENAI001
        ChatCompletionOptions options = new()
        {
            Tools = { MemoryTool.Definition, MemoryTool.UpdateDefinition, MemoryTool.ForgetDefinition },
            ReasoningEffortLevel = new ChatReasoningEffortLevel("none"),
        };
#pragma warning restore OPENAI001

        // ALICE may call the tool, then reply. Stop after a few rounds just in case.
        for (int round = 0; round < 5; round++)
        {
            ChatCompletion completion = await client.CompleteChatAsync(messages, options);

            if (completion.FinishReason != ChatFinishReason.ToolCalls)
                return completion.Content[0].Text;

            // She wants to save or update a memory. Record her request, run it, and tell her the result.
            messages.Add(new AssistantChatMessage(completion));
            foreach (ChatToolCall call in completion.ToolCalls)
            {
                string result = call.FunctionName switch
                {
                    MemoryTool.Name => await SaveMemory(call.FunctionArguments),
                    MemoryTool.UpdateName => await UpdateMemory(call.FunctionArguments),
                    MemoryTool.ForgetName => await ForgetMemory(call.FunctionArguments),
                    _ => $"Unknown tool: {call.FunctionName}",
                };
                messages.Add(new ToolChatMessage(call.Id, result));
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

        db.Memories.Add(new Memory { Fact = fact.Trim() });
        await db.SaveChangesAsync();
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

        Memory? memory = await db.Memories.FindAsync(id);
        if (memory is null)
            return $"Nothing updated: there is no memory [{id}].";

        memory.Fact = fact.Trim();
        await db.SaveChangesAsync();
        return "Updated.";
    }

    private async Task<string> ForgetMemory(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        int id = json.RootElement.TryGetProperty("id", out var idValue) && idValue.TryGetInt32(out int n) ? n : 0;

        Memory? memory = await db.Memories.FindAsync(id);
        if (memory is null)
            return $"Nothing forgotten: there is no memory [{id}].";

        db.Memories.Remove(memory);
        await db.SaveChangesAsync();
        return "Forgotten.";
    }

    // Ask OpenAI to merge the old summary with some older messages into one new summary.
    private async Task<string> Summarize(string? summary, List<Message> older)
    {
        string transcript = string.Join("\n", older.Select(m => $"{m.Role}: {m.Text}"));
        string input = $"Current summary:\n{summary ?? "(empty)"}\n\nOlder messages:\n{transcript}";

        ChatCompletion completion = await client.CompleteChatAsync(
            new SystemChatMessage(SummaryPrompt.Instructions),
            new UserChatMessage(input));
        return completion.Content[0].Text;
    }

    // Use the start of the first message as the conversation's title.
    private static string MakeTitle(string message)
    {
        var text = message.Trim();
        return text.Length <= 50 ? text : text[..50] + "…";
    }
}
