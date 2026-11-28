using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Controllers;

// What Angular gets back when it lists chats or reopens one.
// UpdatedAt: when its newest message was written. Snippet: when searching, the matching bit of a message.
// Agent: who the chat is with, "alice", "dewey" or "claude".
public record ConversationInfo(int Id, string Title, DateTime CreatedAt, DateTime UpdatedAt, string? Snippet = null,
    string Agent = Conversation.Alice);
public record RenameRequest(string? Title);
// AgentLog: Claude's work events for this reply (a JSON list), or null.
// Attachments: the files you attached to this message (empty list if none).
// Id: the message's id (used by Edit / Regenerate).
// OwnModel: her own model wrote this reply. Voice: your 👍 / ✏️ on it (null if none).
public record StoredMessage(int Id, string Role, string Text, DateTime CreatedAt, string? ImageUrl, JsonElement? AgentLog,
    List<AttachmentInfo> Attachments, bool OwnModel = false, VoiceInfo? Voice = null);
public record VoiceInfo(string Kind, string? Text);
public record AttachmentInfo(string Name, string ContentType, string Url);

// Lets Angular show past chats and reopen one after a page reload.
[ApiController]
[Route("api/conversations")]
public class ConversationsController(AliceDbContext db) : ControllerBase
{
    private const int MaxListed = 100;
    public const int MaxTitleLength = 100;

    // GET /api/conversations          → the newest chats (most recently used first)
    // GET /api/conversations?q=rocks  → chats whose title or messages contain "rocks" (any case),
    //                                   with a snippet of the newest matching message
    [HttpGet]
    public async Task<List<ConversationInfo>> List(string? q = null)
    {
        string query = (q ?? "").Trim().ToLower();
        var chats = db.Conversations.AsQueryable();
        Dictionary<int, string> snippets = [];

        if (query.Length > 0)
        {
            // Your messages and the replies (ALICE, DEWEY or Claude) that contain the words (newest first).
            var hits = await db.Messages
                .Where(m => (m.Role == "user" || m.Role == "alice" || m.Role == Conversation.Dewey || m.Role == Conversation.Claude)
                            && m.Text.ToLower().Contains(query))
                .OrderByDescending(m => m.Id)
                .Take(500)
                .Select(m => new { m.ConversationId, m.Text })
                .ToListAsync();
            foreach (var hit in hits)
                snippets.TryAdd(hit.ConversationId, Snippet(hit.Text, query));
            var hitIds = snippets.Keys.ToList();
            chats = chats.Where(c => c.Title.ToLower().Contains(query) || hitIds.Contains(c.Id));
        }

        var rows = await chats
            .Select(c => new
            {
                c.Id, c.Title, c.CreatedAt, c.Agent,
                // the time of its newest message: chats you used recently come first
                UpdatedAt = c.Messages.Max(m => (DateTime?)m.CreatedAt) ?? c.CreatedAt,
            })
            .OrderByDescending(c => c.UpdatedAt)
            .Take(MaxListed)
            .ToListAsync();
        return rows.Select(c => new ConversationInfo(c.Id, c.Title, c.CreatedAt, c.UpdatedAt, snippets.GetValueOrDefault(c.Id), c.Agent))
            .ToList();
    }

    // PATCH /api/conversations/12  { "title": "Rock collection" } → renames the chat.
    [HttpPatch("{id:int}")]
    public async Task<IActionResult> Rename(int id, RenameRequest request)
    {
        string title = (request.Title ?? "").Trim();
        if (title.Length == 0)
            return BadRequest("The name can't be empty.");
        if (title.Length > MaxTitleLength)
            title = title[..MaxTitleLength];

        Conversation? chat = await db.Conversations.FindAsync(id);
        if (chat is null)
            return NotFound();
        chat.Title = title;
        await db.SaveChangesAsync();
        return NoContent();
    }

    // DELETE /api/conversations/12 → deletes the chat for good: its messages, images and attachments too.
    // Facts ALICE saved from it are KEPT (they just forget which message they came from).
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        Conversation? chat = await db.Conversations.FindAsync(id);
        if (chat is null)
            return NotFound();
        db.Conversations.Remove(chat);   // the database removes its messages etc. with it (cascade)
        await db.SaveChangesAsync();
        return NoContent();
    }

    // About 100 characters of the message around the first place the words appear, e.g. "…my favorite rocks are…".
    public static string Snippet(string text, string query)
    {
        const int around = 35;   // characters on each side: fits in two lines of the chat list
        string flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));   // no line breaks
        int at = flat.ToLower().IndexOf(query, StringComparison.Ordinal);
        if (at < 0)
            return flat.Length <= 2 * around ? flat : flat[..(2 * around)] + "…";
        int start = Math.Max(0, at - around);
        int end = Math.Min(flat.Length, at + query.Length + around);
        return (start > 0 ? "…" : "") + flat[start..end] + (end < flat.Length ? "…" : "");
    }

    // GET /api/conversations/12/messages → that chat's messages, oldest first.
    // Only your messages and the replies (ALICE, DEWEY or Claude) ("[memory]" notes are for ALICE, not the screen).
    // Select(...) picks just these columns, so image bytes are NOT loaded here.
    [HttpGet("{id:int}/messages")]
    public async Task<ActionResult<List<StoredMessage>>> Messages(int id)
    {
        if (!await db.Conversations.AnyAsync(c => c.Id == id))
            return NotFound();

        var rows = await db.Messages
            .Where(m => m.ConversationId == id && (m.Role == "user" || m.Role == "alice" || m.Role == Conversation.Dewey || m.Role == Conversation.Claude))
            .OrderBy(m => m.Id)
            .Select(m => new
            {
                m.Id, m.Role, m.Text, m.CreatedAt, ImageId = m.Image != null ? (int?)m.Image.Id : null, m.AgentLog,
                // just names and ids, not the file bytes
                Files = m.Attachments.OrderBy(a => a.Id).Select(a => new { a.Id, a.FileName, a.ContentType }).ToList(),
                m.Model,
                VoiceKind = m.VoiceMark != null ? m.VoiceMark.Kind : null,
                VoiceText = m.VoiceMark != null ? m.VoiceMark.Text : null,
            })
            .ToListAsync();

        return rows.Select(m => new StoredMessage(
                m.Id,
                m.Role,
                m.Text,
                m.CreatedAt,
                m.ImageId is int imageId ? "/api/images/" + imageId : null,
                m.AgentLog is null ? null : JsonDocument.Parse(m.AgentLog).RootElement.Clone(),
                m.Files.Select(f => new AttachmentInfo(f.FileName, f.ContentType, "/api/attachments/" + f.Id)).ToList(),
                m.Role == "alice" && m.Model?.StartsWith(Services.ChatPipeline.OwnModelPrefix) == true,   // (no 👍 for DEWEY)
                m.VoiceKind is null ? null : new VoiceInfo(m.VoiceKind, m.VoiceText)))
            .ToList();
    }
}
