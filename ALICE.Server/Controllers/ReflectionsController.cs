using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;
using ALICE.Server.Brain;

namespace ALICE.Server.Controllers;

// One reflection for the Journal page. When she changed self.md: Before/After are the texts, and
// PreviousVersionId is the version to roll back to (POST /api/self/rollback/{id}) to undo her change.
// IsCurrent: her change is still what self.md says (nothing changed it since), so undoing it is safe.
public record ReflectionInfo(int Id, DateOnly WeekStart, DateOnly WeekEnd, string Text, bool Changed, string Reason,
    int EntryCount, DateTime CreatedAt, int? PreviousVersionId, string? Before, string? After, bool IsCurrent);

public record ReflectionPreview(DateOnly WeekStart, DateOnly WeekEnd, string Text, bool Change, string NewSelf, string Reason);

// ALICE's weekly reflections (Brain/Reflection/WeeklyReflection.cs). They're written automatically after
// each week; these endpoints let you read them and preview one without changing anything.
[ApiController]
[Route("api/reflections")]
public class ReflectionsController(AliceDbContext db, WeeklyReflection reflection, OpenAIService ai) : ControllerBase
{
    // GET /api/reflections → every reflection, newest first.
    [HttpGet]
    public async Task<List<ReflectionInfo>> List()
    {
        var list = await db.Reflections.OrderByDescending(r => r.WeekEnd).ToListAsync();
        var versions = await db.SelfVersions.OrderBy(v => v.Id).Select(v => new { v.Id, v.Text }).ToListAsync();
        return list.Select(r =>
        {
            var after = versions.FirstOrDefault(v => v.Id == r.SelfVersionId);
            var before = after is null ? null : versions.LastOrDefault(v => v.Id < after.Id);
            return new ReflectionInfo(r.Id, r.WeekStart, r.WeekEnd, r.Text, r.Changed, r.Reason, r.EntryCount, r.CreatedAt,
                before?.Id, before?.Text, after?.Text, after is not null && after.Id == versions[^1].Id);
        }).ToList();
    }

    // POST /api/reflections/preview?end=2026-11-22 → what she'd write for the week ending that day (default:
    // the last finished week), WITHOUT saving it or changing self.md. Costs one OpenAI call.
    [HttpPost("preview")]
    public async Task<IActionResult> Preview(DateOnly? end, CancellationToken cancel)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        DateOnly weekEnd = end ?? WeeklyReflection.LastFinishedWeek(today).End;
        if (weekEnd >= today)
            return BadRequest("That week isn't over yet.");
        DateOnly weekStart = weekEnd.AddDays(-6);

        ReflectionResult? result = await reflection.Preview(weekStart, weekEnd, cancel);
        ai.LogUsage(ai.EstimateCost(0, 0));
        if (result is null)
            return NotFound("There are no journal entries that week, so there's nothing to reflect on.");
        return Ok(new ReflectionPreview(weekStart, weekEnd, result.Reflection, result.Change, result.NewSelf, result.Reason));
    }
}
