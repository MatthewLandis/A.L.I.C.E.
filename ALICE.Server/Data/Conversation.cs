namespace ALICE.Server.Data;

// One chat with ALICE. Becomes the "Conversations" table.
public class Conversation
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // A short summary of the older messages that are no longer sent word for word.
    public string? Summary { get; set; }

    // The Id of the last message included in Summary (0 = nothing summarized yet).
    public int SummarizedUpToId { get; set; }

    // The Claude session of this chat's latest coding task, so a follow-up task can continue it
    // ("make the bubbles less round" still knows what Claude just built). Null = none yet.
    public string? ClaudeSessionId { get; set; }

    // Who this chat is with: "alice" (default), "dewey" (her organizer, Brain/Dewey/DeweyChat.cs) or
    // "claude" (the coding agent, directly: every message is a task for it).
    // Chosen when the chat starts and never changes, so they never mix in one chat.
    public string Agent { get; set; } = Alice;

    public const string Alice = "alice";
    public const string Dewey = "dewey";
    public const string Claude = "claude";

    // The agent a new chat asks for, or ALICE if it's missing or unknown.
    public static string AgentFrom(string? requested) =>
        requested is Dewey or Claude ? requested : Alice;

    // All messages in this conversation.
    public List<Message> Messages { get; set; } = [];
}
