using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;
using ALICE.Server.Brain;

namespace ALICE.Server.Controllers;

// One fact as the Memory page shows it, including where it came from (provenance).
public record MemoryInfo(int Id, string Fact, DateTime CreatedAt, int? SourceConversationId, string? SourceConversationTitle);
public record EditMemoryRequest(string Fact);

// The Memory page: see, correct, and delete what ALICE remembers, without pgAdmin.
[ApiController]
[Route("api/memories")]
public class MemoriesController(AliceDbContext db, MemoryService memory) : ControllerBase
{
    // GET /api/memories → every fact, oldest first, with the chat it came from (if known).
    [HttpGet]
    public async Task<List<MemoryInfo>> List() =>
        await db.Memories
            .OrderBy(m => m.Id)
            .Select(m => new MemoryInfo(
                m.Id, m.Fact, m.CreatedAt,
                m.SourceMessage != null ? m.SourceMessage.ConversationId : null,
                m.SourceMessage != null ? m.SourceMessage.Conversation.Title : null))
            .ToListAsync();

    // PUT /api/memories/7  { "fact": "Matthew likes rocks and minerals." }
    // Same checks as ALICE's update_memory (not empty, ≤ 300 characters, not a copy of another fact).
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Edit(int id, EditMemoryRequest request)
    {
        string? problem = await memory.EditFromUser(id, request.Fact ?? "");
        if (problem is null)
            return NoContent();
        return problem.Contains("there is no memory") ? NotFound(problem) : BadRequest(problem);
    }

    // DELETE /api/memories/7
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id) =>
        await memory.DeleteFromUser(id) ? NoContent() : NotFound();
}
