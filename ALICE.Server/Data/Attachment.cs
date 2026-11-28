namespace ALICE.Server.Data;

// A file you attached to one of your messages (a screenshot, a PDF, a code file…).
// Becomes the "Attachments" table. Deleted together with its message.
public class Attachment
{
    public int Id { get; set; }

    public int MessageId { get; set; }
    public Message Message { get; set; } = null!;

    public string FileName { get; set; } = "";    // e.g. "screenshot.png"
    public string ContentType { get; set; } = ""; // e.g. "image/png"
    public byte[] Data { get; set; } = [];        // the file itself (Postgres type: bytea)
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
