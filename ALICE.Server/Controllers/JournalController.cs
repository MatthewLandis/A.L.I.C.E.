using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Controllers;

public record JournalInfo(DateOnly Day, string Text, int MessageCount, DateTime CreatedAt);

// ALICE's daily journal (Services/DailyJournal.cs). Entries are written automatically after each day;
// these endpoints let you read them and ask her to (re)write one.
[ApiController]
[Route("api/journal")]
public class JournalController(AliceDbContext db, DailyJournal journal, OpenAIService ai) : ControllerBase
{
    // GET /api/journal → every entry, newest first.
    [HttpGet]
    public async Task<List<JournalInfo>> List() =>
        await db.JournalEntries
            .OrderByDescending(j => j.Day)
            .Select(j => new JournalInfo(j.Day, j.Text, j.MessageCount, j.CreatedAt))
            .ToListAsync();

    // POST /api/journal/2026-11-20 → write (or rewrite) the entry for that day now.
    // Only finished days: today's entry is written after midnight, once the day is complete.
    [HttpPost("{day}")]
    public async Task<IActionResult> Write(DateOnly day, CancellationToken cancel)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        if (day >= today)
            return BadRequest("That day isn't over yet; ALICE writes about a day once it's finished.");

        JournalEntry? entry = await journal.Write(day, replace: true, cancel);
        ai.LogUsage(ai.EstimateCost(0, 0));
        if (entry is null)
            return NotFound("There are no messages from you on that day, so there's nothing to write about.");
        return Ok(new JournalInfo(entry.Day, entry.Text, entry.MessageCount, entry.CreatedAt));
    }
}
