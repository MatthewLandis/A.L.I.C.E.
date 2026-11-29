using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Prompts;
using ALICE.Server.Services;

namespace ALICE.Server.Brain;

// Her voice (stage 2 training, see training/): the replies you 👍 or ✏️ in the chat, and the export that
// turns them into training conversations.
//
// What can be marked:
// - only saved replies (temporary chats keep nothing),
// - 👍 only on replies from her own model: approving another AI's reply would teach her its voice,
// - not replies that used tools or Claude: the steps in between (tool calls and results) aren't stored,
//   so they couldn't be trained on faithfully.
public class VoiceTraining(AliceDbContext db)
{
    // Messages before a marked reply that go into its training conversation (like ContextWindow.KeepRecent).
    public const int ContextMessages = 20;
    public const int MaxRewriteChars = 8_000;

    // Why this reply can't get this mark, or null if it can.
    public static string? Refusal(Message reply, string kind, string? text)
    {
        if (reply.Role != "alice")
            return "Only ALICE's replies can be marked.";
        if (reply.AgentLog is not null)
            return "Replies that used a tool or Claude can't be used for her voice yet.";
        if (kind == VoiceMark.Approved && reply.Model?.StartsWith(ChatPipeline.OwnModelPrefix) != true)
            return "Only replies from her own model can be approved (this one was written by another AI). Rewrite it instead.";
        if (kind == VoiceMark.Rewritten && string.IsNullOrWhiteSpace(text))
            return "The rewrite can't be empty.";
        if (kind == VoiceMark.Rewritten && text!.Length > MaxRewriteChars)
            return $"The rewrite is too long (at most {MaxRewriteChars:N0} characters).";
        if (kind is not (VoiceMark.Approved or VoiceMark.Rewritten))
            return "Unknown mark.";
        return null;
    }

    public async Task<(int Approved, int Rewritten)> Counts()
    {
        var kinds = await db.VoiceMarks.Select(v => v.Kind).ToListAsync();
        return (kinds.Count(k => k == VoiceMark.Approved), kinds.Count(k => k == VoiceMark.Rewritten));
    }

    // One training conversation per mark, in the exact shape her own model sees in a chat:
    // her trained system prompt, the reference data (facts she had back then), the chat before the reply
    // (earlier replies replaced by your rewrites of them), then the reply: yours if you rewrote it.
    public async Task<List<JsonObject>> Export()
    {
        var marks = await db.VoiceMarks.Include(v => v.Message).OrderBy(v => v.MessageId).ToListAsync();
        var rewrites = marks.Where(v => v.Kind == VoiceMark.Rewritten).ToDictionary(v => v.MessageId, v => v.Text!);
        var memories = await db.Memories.OrderBy(m => m.Id).ToListAsync();
        var tools = new JsonArray(ToolDefinitions().Select(t => (JsonNode)OllamaChat.Tool(t)).ToArray());

        var examples = new List<JsonObject>();
        foreach (VoiceMark mark in marks)
        {
            Message reply = mark.Message;
            if (Refusal(reply, mark.Kind, mark.Text) is not null)   // e.g. rules changed since it was marked
                continue;
            string target = mark.Kind == VoiceMark.Rewritten ? mark.Text!.Trim() : reply.Text.Trim();
            if (target.EndsWith("*(stopped)*"))
                continue;

            var before = await db.Messages
                .Where(m => m.ConversationId == reply.ConversationId && m.Id < reply.Id && (m.Role == "user" || m.Role == "alice"))
                .OrderByDescending(m => m.Id)
                .Take(ContextMessages)
                .Select(m => new { m.Id, m.Role, m.Text, Files = m.Attachments.Select(a => a.FileName).ToList() })
                .ToListAsync();
            before.Reverse();
            while (before.Count > 0 && before[0].Role != "user")   // a conversation starts with you
                before.RemoveAt(0);
            if (before.Count == 0 || before[^1].Role != "user")    // and the reply answers your message
                continue;

            // The facts she knew when she replied (facts forgotten since are gone, and stay gone).
            var known = memories.Where(m => m.CreatedAt <= reply.CreatedAt).ToList();
            var messages = new JsonArray
            {
                OllamaChat.Message("system", OllamaChat.TrainedSystemPrompt),
                OllamaChat.Message("user", ReferenceData.Build(MemoryTools.Describe(known), null)),
            };
            foreach (var m in before)
            {
                if (m.Role == "alice")
                    messages.Add(OllamaChat.Message("assistant", rewrites.GetValueOrDefault(m.Id, WebSources.Remove(m.Text))));
                else
                    messages.Add(OllamaChat.Message("user",
                        string.Concat(m.Files.Select(f => $"[Attached: {f}]\n")) + m.Text));
            }
            messages.Add(OllamaChat.Message("assistant", target));

            examples.Add(new JsonObject
            {
                ["source"] = "voice",
                ["kind"] = mark.Kind,
                ["message_id"] = reply.Id,
                ["messages"] = messages,
                ["tools"] = tools.DeepClone(),
            });
        }
        return examples;
    }

    // The tools her own model gets in a normal chat (ChatPipeline.AskOwnModel): every example carries them,
    // because in a real chat they're always there.
    public static List<OpenAI.Responses.FunctionTool> ToolDefinitions() =>
    [
        HistoryTools.SearchDefinition, SelfFileTools.Definition, MemoryTools.Definition,
        MemoryTools.UpdateDefinition, MemoryTools.ForgetDefinition, HistoryTools.EraseDefinition,
    ];
}
