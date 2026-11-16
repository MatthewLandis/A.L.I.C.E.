namespace ALICE.Server.Data;

// One long-term fact ALICE remembers about the user, across every conversation.
// Becomes the "Memories" table.
public class Memory
{
    public int Id { get; set; }
    public string Fact { get; set; } = "";   // e.g. "User's name is Matt"
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
