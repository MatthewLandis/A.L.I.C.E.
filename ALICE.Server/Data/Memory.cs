namespace ALICE.Server.Data;

// One long-term fact ALICE remembers about the user, across every conversation.
// Becomes the "Memories" table.
public class Memory
{
    public int Id { get; set; }
    public string Fact { get; set; } = "";   // e.g. "User's name is Matt"
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Provenance: the user's message that led to this fact (null for older facts,
    // or if that message was deleted). Lets ALICE say where she learned it,
    // and lets "erase" find the original words.
    public int? MessageId { get; set; }
    public Message? SourceMessage { get; set; }
}
