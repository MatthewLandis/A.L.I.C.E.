using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Controllers;

// AllEditsToFile = "Approve all edits to this file" (only for Claude's file-edit cards, this task only).
// Feedback = what you typed on a plan card ("Suggest changes"); Claude revises its plan with it.
public record ApprovalAnswer(bool Approve, bool AllEditsToFile = false, string? Feedback = null);

// Your answers to approval cards, and whether Claude's worker is running.
[ApiController]
[Route("api/agent")]
public class AgentController(ApprovalBroker approvals, ClaudeAgentClient claude) : ControllerBase
{
    // POST /api/agent/approvals/{id}  { "approve": true }
    // The card is either ALICE's own ("start this task?") or one of Claude's ("edit this file?").
    [HttpPost("approvals/{id:guid}")]
    public async Task<IActionResult> Answer(Guid id, ApprovalAnswer answer)
    {
        string key = id.ToString();
        if (approvals.TryAnswer(key, answer.Approve) || await claude.Answer(key, answer.Approve, answer.AllEditsToFile, answer.Feedback))
            return NoContent();
        return NotFound("That approval isn't waiting anymore (it was answered, timed out, or the task stopped).");
    }

    // POST /api/agent/undo/{id} → { restored, removed, skipped }
    // Puts back the files one Claude task changed, then marks that reply as undone.
    [HttpPost("undo/{id:guid}")]
    public async Task<IActionResult> Undo(Guid id, [FromServices] AliceDbContext db)
    {
        string key = id.ToString();
        UndoResult? result;
        try
        {
            result = await claude.Undo(key);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            return Conflict(ex.Message);
        }
        if (result is null)
            return NotFound("Those changes can't be undone anymore (they were already undone).");

        // The reply whose Claude work offered this Undo.
        Message? message = await db.Messages
            .FromSqlInterpolated($"""SELECT * FROM "Messages" WHERE "AgentLog" @> {UndoNotes.FindPattern(key)}::jsonb""")
            .FirstOrDefaultAsync();
        if (message is not null)
        {
            (message.AgentLog, message.Text) = UndoNotes.Apply(message.AgentLog, message.Text, key, result);
            await db.SaveChangesAsync();
        }
        // note: the line added to the reply, so the chat can show it right away (not only after a reload).
        return Ok(new { result.Restored, result.Removed, result.Skipped, Note = UndoNotes.Summary(result) });
    }

    // GET /api/agent/status → { "running": true }
    [HttpGet("status")]
    public async Task<object> Status() => new { running = await claude.IsRunning() };
}
