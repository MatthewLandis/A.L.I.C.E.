using System.Text;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Prompts;
using ALICE.Server.Prompts.Tools;

namespace ALICE.Server.Services;

// ALICE's daily journal: once a day is over, she reads that day's conversations and writes down what
// happened, what she noticed about the user, how she did, and what she's curious about (Prompts/JournalPrompt.cs).
// One entry per day, only for days with at least one message from you. JournalJob runs this in the background.
public class DailyJournal(AliceDbContext db, IJournalAI ai, Func<string> identity, TimeZoneInfo timeZone, ILogger<DailyJournal> logger)
{
    // How far back she catches up on missed days (e.g. the server was off overnight).
    public const int LookbackDays = 7;
    // Limits on what she reads for one day, so a very busy day can't cost a fortune.
    public const int MaxCharsPerMessage = 1_500;
    public const int MaxTranscriptChars = 80_000;

    // Writes an entry for every finished day in the last week that has messages but no entry yet.
    // Returns how many entries were written.
    public async Task<int> CatchUp(DateTime nowUtc, CancellationToken cancel = default)
    {
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, timeZone));
        DateOnly first = today.AddDays(-LookbackDays);
        var done = await db.JournalEntries.Where(j => j.Day >= first).Select(j => j.Day).ToListAsync(cancel);

        int written = 0;
        for (DateOnly day = first; day < today; day = day.AddDays(1))
        {
            if (!done.Contains(day) && await Write(day, replace: false, cancel) is not null)
                written++;
        }
        return written;
    }

    // Writes the entry for one day. Returns null when there's nothing to write (no messages from you that day,
    // or an entry already exists and replace is false). replace = write it again from scratch.
    public async Task<JournalEntry?> Write(DateOnly day, bool replace, CancellationToken cancel = default)
    {
        JournalEntry? existing = await db.JournalEntries.FirstOrDefaultAsync(j => j.Day == day, cancel);
        if (existing is not null && !replace)
            return null;

        (DateTime from, DateTime to) = UtcRange(day);
        var messages = await db.Messages
            .Where(m => m.CreatedAt >= from && m.CreatedAt < to && (m.Role == "user" || m.Role == "alice" || m.Role == "memory"))
            .OrderBy(m => m.Id)
            .Select(m => new DayMessage(m.ConversationId, m.Conversation.Title, m.Role, m.Text, m.CreatedAt))
            .ToListAsync(cancel);
        int fromUser = messages.Count(m => m.Role == "user");
        if (fromUser == 0)
            return null;

        var memories = await db.Memories.OrderBy(m => m.Id).ToListAsync(cancel);
        string? previous = await db.JournalEntries
            .Where(j => j.Day < day)
            .OrderByDescending(j => j.Day)
            .Select(j => j.Text)
            .FirstOrDefaultAsync(cancel);

        string input = BuildInput(day, identity(), MemoryTools.Describe(memories), previous, messages, timeZone);
        string text = (await ai.WriteJournal(input)).Trim();
        if (text.Length == 0)
        {
            logger.LogWarning("The journal entry for {Day} came back empty; will try again later.", day);
            return null;
        }

        JournalEntry entry = existing ?? new JournalEntry { Day = day };
        entry.Text = text;
        entry.MessageCount = fromUser;
        entry.CreatedAt = DateTime.UtcNow;
        if (existing is null)
            db.JournalEntries.Add(entry);
        await db.SaveChangesAsync(cancel);
        logger.LogInformation("ALICE wrote her journal entry for {Day} ({Count} message(s) from you).", day, fromUser);
        return entry;
    }

    // The start and end of a local day, in UTC (that's how messages are stored).
    public (DateTime From, DateTime To) UtcRange(DateOnly day) =>
        (ToUtc(day.ToDateTime(TimeOnly.MinValue)), ToUtc(day.AddDays(1).ToDateTime(TimeOnly.MinValue)));

    private DateTime ToUtc(DateTime local) =>
        // Midnight can fall in a daylight-saving gap in a few time zones; an hour later always exists.
        timeZone.IsInvalidTime(local) ? TimeZoneInfo.ConvertTimeToUtc(local.AddHours(1), timeZone)
                                      : TimeZoneInfo.ConvertTimeToUtc(local, timeZone);

    // Everything she reads, as one text: identity, facts, yesterday's entry, then the day's messages by conversation.
    public static string BuildInput(DateOnly day, string identity, string facts, string? previous,
        List<DayMessage> messages, TimeZoneInfo timeZone)
    {
        var text = new StringBuilder();
        text.Append($"The day: {day:dddd, MMMM d, yyyy}\n\n");
        text.Append("<identity>\n").Append(ReferenceData.Clean(identity.Trim())).Append("\n</identity>\n\n");
        text.Append("<facts>\n").Append(ReferenceData.Clean(facts)).Append("\n</facts>\n\n");
        text.Append("<previous_entry>\n").Append(ReferenceData.Clean(previous ?? "(none yet)")).Append("\n</previous_entry>\n\n");
        text.Append("<messages>\n");

        int used = 0, shown = 0;
        foreach (var chat in messages.GroupBy(m => m.ConversationId))
        {
            string title = chat.First().Title;
            text.Append($"\n### Conversation: {ReferenceData.Clean(string.IsNullOrWhiteSpace(title) ? "(untitled)" : title)}\n");
            foreach (DayMessage m in chat)
            {
                if (used >= MaxTranscriptChars)
                    break;
                string body = m.Text.Length > MaxCharsPerMessage ? m.Text[..MaxCharsPerMessage] + " …(cut)" : m.Text;
                string time = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(m.CreatedAt, DateTimeKind.Utc), timeZone).ToString("HH:mm");
                string who = m.Role switch { "user" => "User", "alice" => "ALICE", _ => "[memory]" };
                string line = $"[{time}] {who}: {ReferenceData.Clean(body)}\n";
                text.Append(line);
                used += line.Length;
                shown++;
            }
        }
        if (shown < messages.Count)
            text.Append($"\n(…{messages.Count - shown} more message(s) that day not shown: too long to read in full)\n");
        return text.Append("</messages>").ToString();
    }
}

// One message as the journal reads it.
public record DayMessage(int ConversationId, string Title, string Role, string Text, DateTime CreatedAt);

// Runs in the background while the server is up: once an hour it checks whether any finished day still
// needs a journal entry (usually just yesterday, shortly after midnight) and writes it.
public class JournalJob(IServiceScopeFactory scopes, ILogger<JournalJob> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);   // let the server finish starting
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // A background job has no web request, so it makes its own "scope" to get a database connection.
                using IServiceScope scope = scopes.CreateScope();
                var journal = scope.ServiceProvider.GetRequiredService<DailyJournal>();
                if (await journal.CatchUp(DateTime.UtcNow, stoppingToken) > 0)
                {
                    var ai = scope.ServiceProvider.GetRequiredService<OpenAIService>();
                    ai.LogUsage(ai.EstimateCost(0, 0));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Writing the daily journal failed; will try again later.");
            }
            await Task.Delay(Every, stoppingToken);
        }
    }
}
