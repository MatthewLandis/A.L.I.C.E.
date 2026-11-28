namespace ALICE.Server.Data;

// One long-term fact ALICE remembers about the user, across every conversation.
// Becomes the "Memories" table.
public class Memory
{
    public int Id { get; set; }
    public string Fact { get; set; } = "";   // e.g. "User's name is Matt"
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // When you last told D.E.W.E.Y. this fact is still true (his "may be out of date" card). Null = never;
    // then CreatedAt counts. He doesn't ask again about a fact until it's been a while since this date.
    public DateTime? ConfirmedAt { get; set; }

    // Provenance: the user's message that led to this fact (null for older facts,
    // or if that message was deleted). Lets ALICE say where she learned it,
    // and lets "erase" find the original words.
    public int? MessageId { get; set; }
    public Message? SourceMessage { get; set; }
}
