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
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
