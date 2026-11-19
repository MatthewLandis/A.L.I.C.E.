using Microsoft.AspNetCore.Mvc;
using ALICE.Server.Services;

namespace ALICE.Server.Controllers;

// AllEditsToFile = "Approve all edits to this file" (only for Claude's file-edit cards, this task only).
public record ApprovalAnswer(bool Approve, bool AllEditsToFile = false);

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
        if (approvals.TryAnswer(key, answer.Approve) || await claude.Answer(key, answer.Approve, answer.AllEditsToFile))
            return NoContent();
        return NotFound("That approval isn't waiting anymore (it was answered, timed out, or the task stopped).");
    }

    // GET /api/agent/status → { "running": true }
    [HttpGet("status")]
    public async Task<object> Status() => new { running = await claude.IsRunning() };
}
