using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Services;

// Thrown when a message can't be edited or answered again; the message says why.
public class AnswerAgainException(string reason) : Exception(reason);

// Edit and Regenerate: ALICE answers one of your messages again.
//   Regenerate = the same text again.   Edit = your message gets new text first.
// Like in other chat apps, everything after that message is removed first (her replies, memory notes,
// later messages, with their images and attachments), because those followed from the old version.
// Kept: facts she saved (they live in the Memories table), files Claude changed (use Undo for those).
public static class AnswerAgain
{
    // Returns your message, ready to be answered again.
    public static async Task<Message> Prepare(AliceDbContext db, Conversation conversation, int messageId, string newText, string? requestId)
    {
        Message message = await db.Messages
            .Include(m => m.Attachments)
            .FirstOrDefaultAsync(m => m.Id == messageId && m.ConversationId == conversation.Id)
            ?? throw new AnswerAgainException("That message isn't in this chat.");
        if (message.Role != "user")
            throw new AnswerAgainException("Only your own messages can be edited or answered again.");
        if (message.Id <= conversation.SummarizedUpToId)
            throw new AnswerAgainException("That message is too old to edit: it's already part of this chat's summary.");
        if (string.IsNullOrWhiteSpace(newText) && message.Attachments.Count == 0)
            throw new AnswerAgainException("The message can't be empty.");

        if (newText != message.Text)
        {
            message.Text = newText;
            message.Embedding = null;   // its meaning changed: found by search again once re-embedded
        }
        message.RequestId = requestId;  // so a retry of THIS request finds it (see ChatPipeline step 0)

        var later = await db.Messages.Where(m => m.ConversationId == conversation.Id && m.Id > message.Id).ToListAsync();
        db.Messages.RemoveRange(later);
        await db.SaveChangesAsync();
        return message;
    }
}
