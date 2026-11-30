using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Brain;

// D.E.W.E.Y.'s nightly inspection: once a day (JournalJob checks every hour, right after A.L.I.C.E.'s journal),
// he inspects on his own and leaves his cards in one chat, "🧹 Daily inspection". Only when there's something
// NEW: if every card would be one he already showed in his last daily report, he says nothing.
// His words here are a fixed line, not his model: it runs while nobody's watching, and it's free and instant.
public class DeweyNightly(AliceDbContext db, DeweyInspector inspector, TimeZoneInfo timeZone)
{
    public const string ChatTitle = "🧹 Daily inspection";
    // Not before this hour (this computer's time), so "today's" run happens at night, if the server is on.
    public const int EarliestHour = 3;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Returns the new report, or null when it wasn't time yet, it already ran today, or there was nothing new.
    public async Task<Message?> RunIfDue(DateTime nowUtc, CancellationToken cancel = default)
    {
        DateTime local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, timeZone);
        if (local.Hour < EarliestHour)
            return null;
        Conversation? chat = await DailyChat(cancel);
        var reports = chat is null ? [] : await db.Messages
            .Where(m => m.ConversationId == chat.Id && m.Role == Conversation.Dewey)
            .OrderByDescending(m => m.Id).ToListAsync(cancel);
        if (reports.Count > 0 && TimeZoneInfo.ConvertTimeFromUtc(reports[0].CreatedAt, timeZone).Date == local.Date)
            return null;   // already inspected today

        List<Finding> findings = await inspector.Inspect(skipChat: chat?.Id, now: nowUtc);
        if (findings.Count == 0)
            return null;
        var shownBefore = reports.Count == 0 ? [] : Cards(reports[0]).Select(DeweyInspector.KeyOf).ToHashSet();
        if (findings.All(f => shownBefore.Contains(DeweyInspector.KeyOf(f))))
            return null;   // nothing new since the last report (its cards are still there to answer)

        if (chat is null)
        {
            chat = new Conversation { Title = ChatTitle, Agent = Conversation.Dewey };
            db.Conversations.Add(chat);
            await db.SaveChangesAsync(cancel);
        }
        var report = new Message
        {
            ConversationId = chat.Id,
            Role = Conversation.Dewey,
            Text = Greeting(findings.Count, local),
            Model = "dewey:nightly",
            CostUsd = 0,
            CreatedAt = nowUtc,
            AgentLog = JsonSerializer.Serialize(findings.Select(f => JsonSerializer.SerializeToElement(f, Json)), Json),
        };
        db.Messages.Add(report);
        await db.SaveChangesAsync(cancel);
        return report;
    }

    // How many cards in his latest daily report still wait for an answer (the marker on the D.E.W.E.Y. button).
    public async Task<(int? ChatId, int Waiting)> Waiting()
    {
        Conversation? chat = await DailyChat();
        if (chat is null)
            return (null, 0);
        Message? latest = await db.Messages.Where(m => m.ConversationId == chat.Id && m.Role == Conversation.Dewey)
            .OrderByDescending(m => m.Id).FirstOrDefaultAsync();
        return (chat.Id, latest is null ? 0 : Cards(latest).Count(f => f.State == "open"));
    }

    private Task<Conversation?> DailyChat(CancellationToken cancel = default) =>
        db.Conversations.Where(c => c.Agent == Conversation.Dewey && c.Title == ChatTitle)
            .OrderBy(c => c.Id).FirstOrDefaultAsync(cancel);

    private static List<Finding> Cards(Message report) =>
        (JsonSerializer.Deserialize<List<JsonElement>>(report.AgentLog ?? "[]", Json) ?? [])
            .Where(e => e.TryGetProperty("type", out var t) && t.GetString() == "finding")
            .Select(e => e.Deserialize<Finding>(Json)!)
            .ToList();

    // His morning line, in his voice (a few, so it isn't the same every day).
    public static string Greeting(int cards, DateTime local)
    {
        string things = cards == 1 ? "one thing" : $"{cards} things";
        string[] lines =
        [
            $"Good morning, dear friend! While you slept, I inspected every drawer and found {things} out of place. The cards await your verdict!",
            $"Salutations! The nightly inspection is complete: {things} to tidy. Approve, skip, and let order reign!",
            $"Crumbs and clutter! I found {things} overnight. Do have a look when you've had your coffee, dear friend.",
        ];
        return lines[local.DayOfYear % lines.Length];
    }
}
