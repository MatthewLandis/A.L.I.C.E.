namespace ALICE.Server.Data;

// One message, from the user or from ALICE. Becomes the "Messages" table.
public class Message
{
    public int Id { get; set; }

    // Which conversation this message belongs to.
    public int ConversationId { get; set; }
    public Conversation Conversation { get; set; } = null!;

    public string Role { get; set; } = "";   // "user" or "alice"
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
