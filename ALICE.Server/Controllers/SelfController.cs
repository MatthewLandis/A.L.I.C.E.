using Microsoft.AspNetCore.Mvc;
using ALICE.Server.Data;
using ALICE.Server.Services;
using ALICE.Server.Brain;

namespace ALICE.Server.Controllers;

public record SelfInfo(string? Current, List<SelfVersionInfo> Versions);
public record SelfVersionInfo(int Id, string Reason, string Source, DateTime CreatedAt, string Text);

// ALICE's self-written personality (Brain/self.md) and every earlier version of it.
// See Brain/Identity/SelfModel.cs and Brain/README.md.
[ApiController]
[Route("api/self")]
public class SelfController(SelfModel self) : ControllerBase
{
    // GET /api/self → what self.md says now, and every version, newest first.
    [HttpGet]
    public async Task<SelfInfo> Get()
    {
        List<SelfVersion> versions = await self.History();
        return new SelfInfo(self.Current(),
            versions.Select(v => new SelfVersionInfo(v.Id, v.Reason, v.Source, v.CreatedAt, v.Text)).ToList());
    }

    // POST /api/self/rollback/3 → put version 3 back (saved as a new version, so it can be undone too).
    [HttpPost("rollback/{id:int}")]
    public async Task<IActionResult> Rollback(int id)
    {
        string? problem = await self.Rollback(id);
        if (problem is null)
            return NoContent();
        return problem.StartsWith("There is no version") ? NotFound(problem) : BadRequest(problem);
    }
}
