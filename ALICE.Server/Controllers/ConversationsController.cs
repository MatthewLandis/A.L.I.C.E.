using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Controllers;

// What Angular gets back when it lists chats or reopens one.
public record ConversationInfo(int Id, string Title, DateTime CreatedAt);
// AgentLog: Claude's work events for this reply (a JSON list), or null.
// Attachments: the files you attached to this message (empty list if none).
// Id: the message's id (used by Edit / Regenerate).
public record StoredMessage(int Id, string Role, string Text, DateTime CreatedAt, string? ImageUrl, JsonElement? AgentLog,
    List<AttachmentInfo> Attachments);
public record AttachmentInfo(string Name, string ContentType, string Url);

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

        var rows = await db.Messages
            .Where(m => m.ConversationId == id && (m.Role == "user" || m.Role == "alice"))
            .OrderBy(m => m.Id)
            .Select(m => new
            {
                m.Id, m.Role, m.Text, m.CreatedAt, ImageId = m.Image != null ? (int?)m.Image.Id : null, m.AgentLog,
                // just names and ids, not the file bytes
                Files = m.Attachments.OrderBy(a => a.Id).Select(a => new { a.Id, a.FileName, a.ContentType }).ToList(),
            })
            .ToListAsync();

        return rows.Select(m => new StoredMessage(
                m.Id,
                m.Role,
                m.Text,
                m.CreatedAt,
                m.ImageId is int imageId ? "/api/images/" + imageId : null,
                m.AgentLog is null ? null : JsonDocument.Parse(m.AgentLog).RootElement.Clone(),
                m.Files.Select(f => new AttachmentInfo(f.FileName, f.ContentType, "/api/attachments/" + f.Id)).ToList()))
            .ToList();
    }
}
