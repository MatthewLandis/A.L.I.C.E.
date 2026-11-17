using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Controllers;

// What Angular gets back when it lists chats or reopens one.
public record ConversationInfo(int Id, string Title, DateTime CreatedAt);
public record StoredMessage(string Role, string Text, DateTime CreatedAt, string? ImageUrl);

// Lets Angular show past chats and reopen one after a page reload.
[ApiController]
[Route("api/conversations")]
public class ConversationsController(AliceDbContext db) : ControllerBase
{
    // GET /api/conversations → the 50 newest chats.
    [HttpGet]
    public async Task<List<ConversationInfo>> List() =>
        await db.Conversations
            .OrderByDescending(c => c.Id)
            .Take(50)
            .Select(c => new ConversationInfo(c.Id, c.Title, c.CreatedAt))
            .ToListAsync();

    // GET /api/conversations/12/messages → that chat's messages, oldest first.
    // Only your messages and ALICE's replies ("[memory]" notes are for ALICE, not the screen).
    // Select(...) picks just these columns, so image bytes are NOT loaded here.
    [HttpGet("{id:int}/messages")]
    public async Task<ActionResult<List<StoredMessage>>> Messages(int id)
    {
        if (!await db.Conversations.AnyAsync(c => c.Id == id))
            return NotFound();

        return await db.Messages
            .Where(m => m.ConversationId == id && (m.Role == "user" || m.Role == "alice"))
            .OrderBy(m => m.Id)
            .Select(m => new StoredMessage(
                m.Role,
                m.Text,
                m.CreatedAt,
                m.Image != null ? "/api/images/" + m.Image.Id : null))
            .ToListAsync();
    }
}
