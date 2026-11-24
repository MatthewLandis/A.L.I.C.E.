namespace ALICE.Server.Data;

// Your judgement of one of ALICE's replies, for training her voice (stage 2, see training/).
// Becomes the "VoiceMarks" table: at most one per reply.
// - "approved": 👍 "Sounds like her". Only allowed on replies from her own model, so no other AI's
//   writing ever becomes her voice.
// - "rewritten": ✏️ how she should have said it (Text). Her original reply stays in the chat.
public class VoiceMark
{
    public const string Approved = "approved";
    public const string Rewritten = "rewritten";

    public int Id { get; set; }

    public int MessageId { get; set; }
    public Message Message { get; set; } = null!;

    public string Kind { get; set; } = Approved;
    public string? Text { get; set; }   // only for "rewritten"

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
