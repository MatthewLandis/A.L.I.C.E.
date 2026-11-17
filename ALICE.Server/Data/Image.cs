namespace ALICE.Server.Data;

// A picture ALICE created. Becomes the "Images" table.
// It belongs to the reply it was made with, so deleting the conversation
// (which deletes its messages) also deletes its images.
public class Image
{
    public int Id { get; set; }

    // Which of ALICE's replies this image belongs to.
    public int MessageId { get; set; }
    public Message Message { get; set; } = null!;

    public byte[] Data { get; set; } = [];             // the image file itself (Postgres type: bytea)
    public string ContentType { get; set; } = "";      // e.g. "image/webp", tells the browser what kind of file it is
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
