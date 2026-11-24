using Pgvector;

namespace ALICE.Server.Data;

// One message, from the user or from ALICE. Becomes the "Messages" table.
public class Message
{
    public int Id { get; set; }

    // Which conversation this message belongs to.
    public int ConversationId { get; set; }
    public Conversation Conversation { get; set; } = null!;

    public string Role { get; set; } = "";   // "user", "alice", or "memory" (a note about a memory change)
    public string Text { get; set; } = "";

    // If ALICE created an image with this reply, it's in the Images table (null otherwise).
    public Image? Image { get; set; }

    // Files you attached to this message (only on your messages).
    public List<Attachment> Attachments { get; set; } = [];

    // The message's MEANING as 1,536 numbers (an "embedding" from OpenAI), stored with pgvector.
    // Messages that mean similar things have similar numbers, so search can find "login bug"
    // when you ask about an "authentication problem". Null until it has been computed.
    public Vector? Embedding { get; set; }

    // Only on your messages: a random Id Angular sends with each message. If the same Id arrives
    // twice (a retry after a network hiccup), the server returns the first answer instead of redoing it.
    public string? RequestId { get; set; }

    // Only on ALICE's replies: how many input tokens her FIRST call used (= the real size of what she read).
    // The next message uses it to decide whether to fold older messages into the summary.
    public int? ContextTokens { get; set; }

    // Only on ALICE's replies that used Claude: everything Claude showed while working (narration, steps,
    // file changes with +/− counts, checklist, approval cards), as a JSON list of events — so a reopened
    // chat shows the same work view. Null when Claude wasn't used.
    public string? AgentLog { get; set; }

    // Only on ALICE's replies: which model wrote it, e.g. "ollama:alice:stage1" (her own) or "openai:gpt-6.2-astra".
    // Null on replies from before this was recorded. Only her own model's replies can be 👍'd for her voice.
    public string? Model { get; set; }

    // Your 👍 / ✏️ on this reply for training her voice (null if you haven't marked it).
    public VoiceMark? VoiceMark { get; set; }

    // Only on ALICE's replies: estimated cost in US dollars (null until prices are set in appsettings.json).
    public decimal? CostUsd { get; set; }

    // Token usage for this reply (only on ALICE's replies), so costs can be checked with SQL.
    public int? InputTokens { get; set; }      // everything sent to OpenAI, all rounds added up
    public int? CachedTokens { get; set; }     // the part of InputTokens OpenAI had cached (cheaper)
    public int? OutputTokens { get; set; }     // everything she wrote, including hidden reasoning
    public int? ReasoningTokens { get; set; }  // the hidden-reasoning part of OutputTokens
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
