using System.Text;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Brain;

// ALICE's weekly reflection: after each week (Monday to Sunday) she reads that week's journal entries and
// disagreements, writes down what she learned, and may change her personality (Brain/Identity/self.md) on her own.
// Changes go through SelfModel, so every version is kept and you can roll any of them back.
// JournalJob runs this in the background, right after the daily journal (so Sunday's entry is written first).
public class WeeklyReflection(AliceDbContext db, IReflectionAI ai, SelfModel self, Func<string> core,
    TimeZoneInfo timeZone, ILogger<WeeklyReflection> logger)
{
    // A change that throws away more than half of self.md is refused: that's a rewrite, not an edit
    // (or a reply that got cut short).
    public const double MinKeptFraction = 0.5;
    // How many recent self.md versions she sees, so she knows what changed lately and who changed it.
    public const int HistoryShown = 3;
    public const int MaxDisagreements = 60;
    // The automatic weekly run needs at least this many journal entries that week: one day isn't a pattern.
    public const int MinEntries = 3;

    // The latest week that's completely over, Monday to Sunday. On a Sunday that's the week before,
    // because today isn't finished yet.
    public static (DateOnly Start, DateOnly End) LastFinishedWeek(DateOnly today)
    {
        int back = (int)today.DayOfWeek;   // Sunday = 0, Monday = 1, ...
        DateOnly end = today.AddDays(back == 0 ? -7 : -back);
        return (end.AddDays(-6), end);
    }

    // Reflects on the last finished week if she hasn't yet. Returns the reflection, or null if there was
    // nothing to do (already done, or fewer than MinEntries journal entries that week).
    public async Task<Reflection?> CatchUp(DateTime nowUtc, CancellationToken cancel = default)
    {
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, timeZone));
        var (start, end) = LastFinishedWeek(today);
        if (await db.Reflections.AnyAsync(r => r.WeekEnd == end, cancel))
            return null;
        if (await db.JournalEntries.CountAsync(j => j.Day >= start && j.Day <= end, cancel) < MinEntries)
            return null;
        return await Write(start, end, cancel);
    }

    // Reflects on one week, saves the reflection, and applies her change to self.md if she made one.
    public async Task<Reflection?> Write(DateOnly start, DateOnly end, CancellationToken cancel = default)
    {
        var (result, entries) = await Ask(start, end, cancel);
        if (result is null)
            return null;

        var reflection = new Reflection
        {
            WeekStart = start, WeekEnd = end, Text = result.Reflection.Trim(), EntryCount = entries,
        };
        if (result.Change)
        {
            string? problem = CheckSize(self.Current(), result.NewSelf);
            SelfVersion? version = null;
            if (problem is null)
                (problem, version) = await self.Update(result.NewSelf, result.Reason, "alice");
            if (version is not null)
            {
                reflection.Changed = true;
                reflection.Reason = result.Reason.Trim();
                reflection.SelfVersionId = version.Id;
                logger.LogInformation("ALICE changed self.md after reflecting on {Start}–{End}: {Reason}", start, end, reflection.Reason);
            }
            else
            {
                reflection.Reason = $"Not applied ({problem}) She wanted to: {result.Reason.Trim()}";
                logger.LogWarning("ALICE's self.md change for {Start}–{End} was refused: {Problem}", start, end, problem);
            }
        }
        db.Reflections.Add(reflection);
        await db.SaveChangesAsync(cancel);
        logger.LogInformation("ALICE reflected on {Start}–{End} ({Entries} journal entries).", start, end, entries);
        return reflection;
    }

    // What she would write for that week, without saving anything or changing self.md.
    public async Task<ReflectionResult?> Preview(DateOnly start, DateOnly end, CancellationToken cancel = default) =>
        (await Ask(start, end, cancel)).Result;

    private async Task<(ReflectionResult? Result, int Entries)> Ask(DateOnly start, DateOnly end, CancellationToken cancel)
    {
        var entries = await db.JournalEntries
            .Where(j => j.Day >= start && j.Day <= end).OrderBy(j => j.Day).ToListAsync(cancel);
        if (entries.Count == 0)
            return (null, 0);   // nothing happened that week: nothing to reflect on

        var disagreements = await db.Disagreements
            .Where(d => d.Day >= start && d.Day <= end).OrderBy(d => d.Day).ThenBy(d => d.Id)
            .Take(MaxDisagreements).ToListAsync(cancel);
        var history = await db.SelfVersions.OrderByDescending(v => v.Id).Take(HistoryShown).ToListAsync(cancel);
        Reflection? previous = await db.Reflections
            .Where(r => r.WeekEnd < end).OrderByDescending(r => r.WeekEnd).FirstOrDefaultAsync(cancel);

        string input = BuildInput(start, end, core(), self.Current(), history, previous, entries, disagreements);
        ReflectionResult? result = await ai.Reflect(input);
        if (result is null || string.IsNullOrWhiteSpace(result.Reflection))
        {
            logger.LogWarning("The reflection for {Start}–{End} came back empty; will try again later.", start, end);
            return (null, entries.Count);
        }
        return (result, entries.Count);
    }

    // Refuses a "change" that would throw away most of self.md. Null = fine.
    public static string? CheckSize(string? current, string proposed)
    {
        int now = (current ?? "").Trim().Length;
        int next = (proposed ?? "").Trim().Length;
        return now > 0 && next < now * MinKeptFraction
            ? $"the new self.md is {next:N0} characters, less than half of the current {now:N0}; that's a rewrite, not an edit."
            : null;
    }

    // Everything she reads, as one text.
    public static string BuildInput(DateOnly start, DateOnly end, string core, string? selfText,
        List<SelfVersion> history, Reflection? previous, List<JournalEntry> entries, List<Disagreement> disagreements)
    {
        var text = new StringBuilder();
        text.Append($"The week: {start:dddd, MMMM d} to {end:dddd, MMMM d, yyyy}\n\n");
        text.Append("<core>\n").Append(ReferenceData.Clean(core.Trim())).Append("\n</core>\n\n");
        text.Append("<self>\n").Append(ReferenceData.Clean((selfText ?? "(empty)").Trim())).Append("\n</self>\n\n");

        text.Append("<self_history>\n");
        foreach (SelfVersion v in history)
            text.Append($"- {v.CreatedAt:yyyy-MM-dd}, {v.Source}: {ReferenceData.Clean(v.Reason)}\n");
        text.Append("</self_history>\n\n");

        text.Append("<previous_reflection>\n");
        text.Append(previous is null ? "(none yet)"
            : ReferenceData.Clean(previous.Text) + (previous.Changed ? $"\n(You changed self.md: {ReferenceData.Clean(previous.Reason)})" : "\n(You didn't change self.md.)"));
        text.Append("\n</previous_reflection>\n\n");

        text.Append("<journal>\n");
        foreach (JournalEntry j in entries)
            text.Append($"\n### {j.Day:dddd, MMMM d}\n").Append(ReferenceData.Clean(j.Text.Trim())).Append('\n');
        text.Append("</journal>\n\n");

        text.Append("<disagreements>\n");
        if (disagreements.Count == 0)
            text.Append("(none this week)\n");
        foreach (Disagreement d in disagreements)
            text.Append($"- {d.Day:ddd}, with {d.With}, \"{ReferenceData.Clean(d.Topic)}\": {d.Outcome}. " +
                        $"You: {ReferenceData.Clean(d.HerPosition)} Them: {ReferenceData.Clean(d.TheirPosition)} " +
                        $"Why: {ReferenceData.Clean(d.Why)}\n");
        return text.Append("</disagreements>").ToString();
    }
}
