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

    // All messages in this conversation.
    public List<Message> Messages { get; set; } = [];
}
