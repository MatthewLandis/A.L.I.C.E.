using System.Text.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Brain;

// ALICE's daily journal: once a day is over, she reads that day's conversations and writes down what
// happened, what she noticed about the user, how she did, and what she's curious about (Brain/Journal/JournalPrompt.cs).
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
            // (her own chats only: chats with DEWEY aren't part of her day)
            .Where(m => m.CreatedAt >= from && m.CreatedAt < to && (m.Role == "user" || m.Role == "alice" || m.Role == "memory")
                        && m.Conversation.Agent == Conversation.Alice)
            .OrderBy(m => m.Id)
            .Select(m => new DayMessage(m.ConversationId, m.Conversation.Title, m.Role, m.Text, m.CreatedAt, m.AgentLog))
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
        JournalResult? result = await ai.WriteJournal(input);
        string text = (result?.Entry ?? "").Trim();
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

        // The day's disagreements replace any from an earlier write of this day.
        db.Disagreements.RemoveRange(db.Disagreements.Where(d => d.Day == day));
        var found = Disagreements(day, result!.Disagreements);
        db.Disagreements.AddRange(found);

        await db.SaveChangesAsync(cancel);
        logger.LogInformation("ALICE wrote her journal entry for {Day} ({Count} message(s) from you, {Disagreements} disagreement(s)).",
            day, fromUser, found.Count);
        return entry;
    }

    public const int MaxDisagreementsPerDay = 20;
    public const int MaxFieldChars = 500;

    // Turns what the model listed into rows, dropping anything malformed (unknown outcome, empty topic).
    public static List<Disagreement> Disagreements(DateOnly day, IEnumerable<FoundDisagreement>? found)
    {
        static string Cut(string? s) { s = (s ?? "").Trim(); return s.Length > MaxFieldChars ? s[..MaxFieldChars] : s; }
        return (found ?? [])
            .Where(f => f.With is "user" or "claude"
                        && Disagreement.Outcomes.ContainsKey(f.Outcome ?? "")
                        && !string.IsNullOrWhiteSpace(f.Topic))
            .Take(MaxDisagreementsPerDay)
            .Select(f => new Disagreement
            {
                Day = day,
                With = f.With,
                Topic = Cut(f.Topic),
                HerPosition = Cut(f.HerPosition),
                TheirPosition = Cut(f.TheirPosition),
                Outcome = f.Outcome,
                Why = Cut(f.Why),
            })
            .ToList();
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
                string line = "";
                foreach (string note in SecondOpinions(m.AgentLog))
                    line += $"[{time}] Claude (second opinion on my draft): {ReferenceData.Clean(note)}\n";
                line += $"[{time}] {who}: {ReferenceData.Clean(body)}\n";
                text.Append(line);
                used += line.Length;
                shown++;
            }
        }
        if (shown < messages.Count)
            text.Append($"\n(…{messages.Count - shown} more message(s) that day not shown: too long to read in full)\n");
        return text.Append("</messages>").ToString();
    }

    // Claude's second opinions saved with one of her replies (the "second_opinion" events in AgentLog;
    // only saved when Claude added something or disagreed), as one line each: verdict, note and points.
    public static List<string> SecondOpinions(string? agentLog)
    {
        var notes = new List<string>();
        if (string.IsNullOrWhiteSpace(agentLog))
            return notes;
        try
        {
            using JsonDocument json = JsonDocument.Parse(agentLog);
            if (json.RootElement.ValueKind != JsonValueKind.Array)
                return notes;
            foreach (JsonElement e in json.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || Str(e, "type") != "second_opinion")
                    continue;
                string note = $"{Str(e, "verdict")}. {Str(e, "note")}".Trim();
                if (e.TryGetProperty("points", out JsonElement points) && points.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement p in points.EnumerateArray())
                        note += $" [{Str(p, "severity")}] {Str(p, "claim")}: {Str(p, "issue")}";
                notes.Add(note.Length > MaxCharsPerMessage ? note[..MaxCharsPerMessage] + " …(cut)" : note);
            }
        }
        catch (JsonException) { }   // an unreadable log just means no notes
        return notes;
    }

    // Reads a text property whatever its casing ("note" or "Note"): the log is written with web (camelCase) names.
    private static string Str(JsonElement e, string name)
    {
        foreach (JsonProperty p in e.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString() ?? "";
        return "";
    }
}

// One message as the journal reads it. AgentLog: only on her replies, where Claude's second opinion is saved.
public record DayMessage(int ConversationId, string Title, string Role, string Text, DateTime CreatedAt, string? AgentLog = null);

// Runs in the background while the server is up: once an hour it checks whether any finished day still
// needs a journal entry (usually just yesterday, shortly after midnight) and writes it. Then, once a week
// is over, her weekly reflection (Brain/Reflection/WeeklyReflection.cs), after Sunday's entry is written.
public class JournalJob(IServiceScopeFactory scopes, ILogger<JournalJob> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);   // let the server finish starting
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // A background job has no web request, so it makes its own "scope" to get a database connection.
                    using IServiceScope scope = scopes.CreateScope();
                    var journal = scope.ServiceProvider.GetRequiredService<DailyJournal>();
                    int written = await journal.CatchUp(DateTime.UtcNow, stoppingToken);
                    var reflection = scope.ServiceProvider.GetRequiredService<WeeklyReflection>();
                    bool reflected = await reflection.CatchUp(DateTime.UtcNow, stoppingToken) is not null;
                    if (written > 0 || reflected)
                    {
                        var ai = scope.ServiceProvider.GetRequiredService<OpenAIService>();
                        ai.LogUsage(ai.EstimateCost(0, 0));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Writing the journal or weekly reflection failed; will try again later.");
                }
                // D.E.W.E.Y.'s nightly inspection (once a day, after the journal; only when there's something new).
                try
                {
                    using IServiceScope scope = scopes.CreateScope();
                    var nightly = scope.ServiceProvider.GetRequiredService<DeweyNightly>();
                    if (await nightly.RunIfDue(DateTime.UtcNow, stoppingToken) is { } report)
                        logger.LogInformation("D.E.W.E.Y.'s nightly inspection left a report (message {Id}).", report.Id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "D.E.W.E.Y.'s nightly inspection failed; will try again later.");
                }
                await Task.Delay(Every, stoppingToken);
            }
        }
        // The server is shutting down (or failed to start): stop quietly. Without this the cancelled wait
        // escapes as a TaskCanceledException, and the debugger stops on it as "user-unhandled".
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
