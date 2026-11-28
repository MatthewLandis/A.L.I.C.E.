using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;
using ALICE.Server.Brain;

namespace ALICE.Server.Controllers;

public record JournalInfo(DateOnly Day, string Text, int MessageCount, DateTime CreatedAt, List<DisagreementInfo> Disagreements);
public record DisagreementInfo(int Id, DateOnly Day, string With, string Topic, string HerPosition, string TheirPosition,
    string Outcome, string Why);
// How often each outcome happened over a period: what her weekly reflection will look at.
public record DisagreementSummary(DateOnly From, DateOnly To, int Total, Dictionary<string, int> ByOutcome, List<DisagreementInfo> Items);

// ALICE's daily journal (Brain/Journal/DailyJournal.cs) and her disagreement tracker.
// Entries are written automatically after each day; these endpoints let you read them and ask her to (re)write one.
[ApiController]
[Route("api/journal")]
public class JournalController(AliceDbContext db, DailyJournal journal, OpenAIService ai) : ControllerBase
{
    // GET /api/journal → every entry, newest first, each with that day's disagreements.
    [HttpGet]
    public async Task<List<JournalInfo>> List()
    {
        var entries = await db.JournalEntries.OrderByDescending(j => j.Day).ToListAsync();
        var byDay = (await db.Disagreements.OrderBy(d => d.Id).ToListAsync()).ToLookup(d => d.Day);
        return entries.Select(j => Info(j, byDay[j.Day])).ToList();
    }

    // GET /api/journal/disagreements?days=7 → the last week's disagreements, with a count per outcome.
    [HttpGet("disagreements")]
    public async Task<DisagreementSummary> Disagreements(int days = 7)
    {
        days = Math.Clamp(days, 1, 365);
        DateOnly to = DateOnly.FromDateTime(DateTime.Now);
        DateOnly from = to.AddDays(-days);
        var items = await db.Disagreements.Where(d => d.Day >= from).OrderBy(d => d.Day).ThenBy(d => d.Id).ToListAsync();
        var counts = Disagreement.Outcomes.Keys.ToDictionary(o => o, o => items.Count(d => d.Outcome == o));
        return new DisagreementSummary(from, to, items.Count, counts, items.Select(Info).ToList());
    }

    // POST /api/journal/2026-11-20 → write (or rewrite) the entry for that day now, and its disagreements.
    // Only finished days: today's entry is written after midnight, once the day is complete.
    [HttpPost("{day}")]
    public async Task<IActionResult> Write(DateOnly day, CancellationToken cancel)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        if (day >= today)
            return BadRequest("That day isn't over yet; A.L.I.C.E. writes about a day once it's finished.");

        JournalEntry? entry = await journal.Write(day, replace: true, cancel);
        ai.LogUsage(ai.EstimateCost(0, 0));
        if (entry is null)
            return NotFound("There are no messages from you on that day, so there's nothing to write about.");
        var found = await db.Disagreements.Where(d => d.Day == day).OrderBy(d => d.Id).ToListAsync(cancel);
        return Ok(Info(entry, found));
    }

    private static JournalInfo Info(JournalEntry j, IEnumerable<Disagreement> found) =>
        new(j.Day, j.Text, j.MessageCount, j.CreatedAt, found.Select(Info).ToList());

    private static DisagreementInfo Info(Disagreement d) =>
        new(d.Id, d.Day, d.With, d.Topic, d.HerPosition, d.TheirPosition, d.Outcome, d.Why);
}
