using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Brain;

// One thing D.E.W.E.Y.'s inspection found, shown as a card in his reply.
// - Kind: what was found (see the constants below). Action: what the card's buttons do.
// - Items: the facts, chats or files it's about, with their text AT INSPECTION TIME. Approving checks they
//   haven't changed since; if they have, nothing happens and you're asked to inspect again.
// - Suggestion: the proposed new text (merged fact), editable on the card before you approve.
// - State: "open", "done" or "skipped"; Result: what happened when you approved.
// - Command: disk cards only, the commands for YOU to run (D.E.W.E.Y. never deletes files himself).
// - Key: what was found, in words that stay the same between inspections. Skip saves it, and a card with a
//   skipped key is never shown again (see DeweyDismissal). Null = made from Kind + Items (KeyOf).
public record Finding(
    string Id, string Kind, string Action, string Title, string Detail,
    List<FindingItem> Items, string? Suggestion = null, string State = "open", string? Result = null,
    string? Command = null, string? Key = null)
{
    [JsonPropertyName("type")] public string Type => "finding";   // how it travels as a chat event

    public const string DuplicateFacts = "duplicate_facts";   // the same fact saved more than once
    public const string SimilarFacts = "similar_facts";       // two facts that seem to be about the same thing
    public const string ConflictingFacts = "conflicting_facts"; // two facts that may not both be true
    public const string StaleFacts = "stale_facts";           // a fact that may be out of date
    public const string UnansweredChats = "unanswered_chats"; // chats where nobody ever replied
    public const string DuplicateTitles = "duplicate_titles"; // several chats with the same name
    public const string UntitledChats = "untitled_chats";     // chats without a name
    public const string UnusedModels = "unused_models";       // Ollama models nothing uses (DeweyDiskCheck)
    public const string OldTrainingFiles = "old_training_files"; // full-size copies of old versions (DeweyDiskCheck)
    public const string UnfinishedTasks = "unfinished_tasks"; // a Claude task that stopped or failed
    public const string JournalQuestions = "journal_questions"; // questions A.L.I.C.E. wrote in her journal

    public const string DeleteFacts = "delete_facts";   // delete every item except the first
    public const string MergeFacts = "merge_facts";     // first item gets Suggestion, the others are deleted
    public const string ResolveConflict = "resolve_conflict"; // keep the first, keep the second, or combine
    public const string ReviewFact = "review_fact";     // still true, edit, or delete
    public const string DeleteChats = "delete_chats";   // delete every item (permanent)
    public const string RenameChats = "rename_chats";   // each item gets its NewText
    public const string CheckRemoved = "check_removed"; // you removed them yourself: check they're gone
    public const string OpenChat = "open_chat";         // a reminder: open the chat (the item's Id) to look
    public const string Note = "note";                  // a reminder only: nothing to approve, just dismiss
}

// Id = the fact's or chat's id (0 for disk items and journal questions); Text = its fact, title, name or question;
// NewText = its new title (renames only); Size = how big it is (disk items only, e.g. "5.0 GB").
public record FindingItem(int Id, string Text, string? NewText = null, string? Size = null);

// D.E.W.E.Y.'s inspection. It only FINDS things; nothing changes until you approve a card (DeweyFixes).
// Plain code finds every candidate, so he can't imagine problems or miss obvious ones. His model is asked
// only one narrow yes/no question: whether two facts on the same subject contradict each other.
// - disk: the disk report (DeweyDiskCheck); null = no disk cards (as in most tests).
// - conflicts: asks his model "can both facts be true?" (DeweyJudge); null = never asked, they stay merge cards.
public partial class DeweyInspector(AliceDbContext db, DeweyDiskCheck? disk = null,
    Func<string, string, Task<bool>>? conflicts = null)
{
    // At most this many cards per inspection, so a very messy database doesn't flood the chat.
    public const int MaxFindings = 20;
    // At most this many "do these conflict?" questions to his model per inspection (each takes a moment).
    public const int MaxConflictChecks = 8;
    // A fact with time-bound wording ("currently", "is learning") is checked this long after it was saved
    // or last confirmed; any other fact after a year.
    public static readonly TimeSpan TimeBoundAge = TimeSpan.FromDays(30);
    public static readonly TimeSpan AnyFactAge = TimeSpan.FromDays(365);
    // A.L.I.C.E.'s journal questions are reminded about once they're this old (she may still bring them up herself).
    public const int JournalQuestionDays = 7;
    public const int MaxJournalCards = 3;
    public const int MaxUnfinishedCards = 5;

    // skipChat: the D.E.W.E.Y. chat doing the inspecting (it would otherwise count as an unanswered chat
    // while his reply is being written). now: for tests; null = the current time.
    public async Task<List<Finding>> Inspect(int? skipChat = null, DateTime? now = null)
    {
        DateTime nowUtc = now ?? DateTime.UtcNow;
        var memories = await db.Memories.OrderBy(m => m.Id).ToListAsync();
        var facts = memories.Select(m => new FindingItem(m.Id, m.Fact)).ToList();
        var chats = await db.Conversations
            .Where(c => c.Id != skipChat)
            .OrderBy(c => c.Id)
            .Select(c => new ChatInfo(c.Id, c.Title, c.Messages.Count(m => m.Role != "user" && m.Role != "memory"),
                c.Messages.OrderBy(m => m.Id).Select(m => m.Text).FirstOrDefault()))
            .ToListAsync();

        var findings = new List<Finding>();
        findings.AddRange(FindDuplicateFacts(facts));
        findings.AddRange(await CheckConflicts(FindSimilarFacts(facts).ToList()));
        findings.AddRange(FindStaleFacts(memories, nowUtc));
        if (disk is not null)
            findings.AddRange(await disk.Inspect());   // before the chats: a few cards, but the biggest win
        findings.AddRange(await FindUnfinishedTasks(skipChat));
        findings.AddRange(await FindJournalQuestions(nowUtc));
        findings.AddRange(FindUnansweredChats(chats));
        findings.AddRange(FindDuplicateTitles(chats));
        findings.AddRange(FindUntitledChats(chats));

        // Don't nag: cards you skipped before ("not a problem") are never shown again.
        var dismissed = (await db.DeweyDismissals.Select(d => d.Key).ToListAsync()).ToHashSet();
        return findings
            .Select(f => f with { Key = KeyOf(f) })
            .Where(f => !dismissed.Contains(f.Key!))
            .Take(MaxFindings)
            .Select((f, i) => f with { Id = $"f{i + 1}" })
            .ToList();
    }

    // Did you ask D.E.W.E.Y. to inspect? Plain word matching (not his model, which might miss it or imagine it):
    // "inspect" / "inspection" anywhere, or a tidying word together with something of A.L.I.C.E.'s to tidy,
    // e.g. "tidy up her memory", "can you check the chats?", "clean up everything".
    // "I reorganized my closet" doesn't count: no memory, chats, files or "everything" in it.
    public static bool AskedFor(string message) =>
        InspectWord().IsMatch(message) || (TidyWord().IsMatch(message) && TidyTarget().IsMatch(message));

    [GeneratedRegex(@"\binspect(ion|ions)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex InspectWord();

    [GeneratedRegex(@"\b(tidy|clean|cleanup|declutter|organi[sz]e|sort|check|look over|go through)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TidyWord();

    [GeneratedRegex(@"\b(memory|memories|facts|chats?|conversations|files|disk|models|everything|alice'?s?|a\.l\.i\.c\.e\.?'?s?)\b|\bthe (place|system|drawers)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex TidyTarget();

    // What a card is about, in words that stay the same between inspections (see Finding.Key).
    public static string KeyOf(Finding f) =>
        f.Key ?? f.Kind + ":" + string.Join("|", f.Items.Select(i => $"{i.Id}={i.Text}"));

    public record ChatInfo(int Id, string Title, int Replies, string? FirstMessage);

    // ---------- facts ----------

    // The same fact (ignoring case, spaces and a final period) saved more than once: keep the oldest.
    public static IEnumerable<Finding> FindDuplicateFacts(List<FindingItem> memories) =>
        memories.GroupBy(m => MemoryService.Normalize(m.Text))
            .Where(g => g.Count() > 1)
            .Select(g => new Finding("", Finding.DuplicateFacts, Finding.DeleteFacts,
                $"The same fact is saved {g.Count()} times",
                $"Keep [{g.First().Id}] and delete the copies.", g.ToList()));

    // Two different facts that share their key words (the same word check A.L.I.C.E.'s clean-up uses):
    // probably about the same thing. The suggestion simply joins them; you can edit it before approving.
    public static IEnumerable<Finding> FindSimilarFacts(List<FindingItem> memories)
    {
        var distinct = memories.GroupBy(m => MemoryService.Normalize(m.Text)).Select(g => g.First()).ToList();
        if (distinct.Count < 2)
            yield break;
        var words = distinct.ToDictionary(m => m.Id, m => MemoryService.KeyWords(m.Text));
        // Words in most facts (like the user's name) don't make two facts similar.
        var common = words.Values.SelectMany(w => w).GroupBy(w => w)
            .Where(g => g.Count() >= 3 && g.Count() > distinct.Count / 2.0).Select(g => g.Key).ToHashSet();

        var used = new HashSet<int>();   // each fact in at most one suggestion, so merges never overlap
        for (int i = 0; i < distinct.Count; i++)
            for (int j = i + 1; j < distinct.Count; j++)
            {
                FindingItem a = distinct[i], b = distinct[j];
                if (used.Contains(a.Id) || used.Contains(b.Id))
                    continue;
                // One shared key word is enough, like A.L.I.C.E.'s own clean-up check (MemoryService.ShouldCleanup):
                // "dog" is too short to count, so "Biscuit" is often the only link. A wrong guess is just a Skip.
                var shared = words[a.Id].Intersect(words[b.Id]).Except(common).ToList();
                if (shared.Count == 0)
                    continue;
                used.Add(a.Id);
                used.Add(b.Id);
                yield return new Finding("", Finding.SimilarFacts, Finding.MergeFacts,
                    "These two facts look like the same subject",
                    $"Both mention: {string.Join(", ", shared)}. Combine them into one fact (edit it first if you like).",
                    [a, b], Joined(a.Text, b.Text));
            }
    }

    // For each pair of similar facts, his model answers one question: can both be true at the same time?
    // "No" turns the merge card into a conflict card (keep one, or combine). If his model isn't reachable,
    // the merge cards stay as they are.
    private async Task<List<Finding>> CheckConflicts(List<Finding> similar)
    {
        if (conflicts is null)
            return similar;
        var result = new List<Finding>();
        for (int i = 0; i < similar.Count; i++)
        {
            Finding f = similar[i];
            bool conflict = false;
            if (i < MaxConflictChecks)
            {
                try { conflict = await conflicts(f.Items[0].Text, f.Items[1].Text); }
                catch (Exception) { /* no answer: leave it a merge card */ }
            }
            result.Add(conflict
                ? f with
                {
                    Kind = Finding.ConflictingFacts, Action = Finding.ResolveConflict,
                    Title = "These two facts may not both be true",
                    Detail = "Worth a look: keep the one that's right, or combine them (edit first if you like).",
                }
                : f);
        }
        return result;
    }

    // A fact that may be out of date: time-bound wording a month after it was saved (or you last confirmed it),
    // or any fact after a year. "Still true" on the card sets ConfirmedAt, so he won't ask again for a while.
    public static IEnumerable<Finding> FindStaleFacts(List<Memory> memories, DateTime nowUtc)
    {
        foreach (Memory m in memories)
        {
            DateTime since = m.ConfirmedAt ?? m.CreatedAt;
            TimeSpan age = nowUtc - since;
            bool timeBound = TimeBound().IsMatch(m.Fact) || PastDate(m.Fact, nowUtc);
            if (!(timeBound && age >= TimeBoundAge) && age < AnyFactAge)
                continue;
            int days = (int)age.TotalDays;
            string when = m.ConfirmedAt is null ? $"saved {days} days ago" : $"last confirmed {days} days ago";
            yield return new Finding("", Finding.StaleFacts, Finding.ReviewFact,
                "This fact may be out of date",
                timeBound ? $"It sounds time-bound, and was {when}. Still true?" : $"It was {when}. Still true?",
                [new FindingItem(m.Id, m.Fact)], m.Fact,
                Key: $"{Finding.StaleFacts}:{m.Id}={m.Fact}@{since:yyyy-MM-dd}");
        }
    }

    // Wording that describes "now" rather than "always".
    [GeneratedRegex(@"\b(currently|right now|at the moment|these days|this (week|weekend|month|year|semester)|" +
                    @"next (week|month|year)|tomorrow|tonight|today|recently|lately|soon|" +
                    @"is (learning|planning|thinking about|trying|working on|looking for|studying|training for)|" +
                    @"plans? to|going to|wants to start)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TimeBound();

    // A year that's already over ("in 2025"), so the fact describes the past or an old plan.
    private static bool PastDate(string fact, DateTime nowUtc) =>
        Year().Matches(fact).Any(m => int.Parse(m.Value) < nowUtc.Year);

    [GeneratedRegex(@"\b(19|20)\d\d\b")]
    private static partial Regex Year();

    private static string Joined(string a, string b)
    {
        string joined = a.TrimEnd('.', ' ') + "; " + b.TrimEnd('.', ' ');
        return joined.Length <= MemoryService.MaxFactLength ? joined : a;
    }

    // ---------- unfinished things ----------

    // Claude tasks that stopped (you pressed Stop) or failed, and weren't picked up again later in that chat.
    // One card per chat, with a button to open it.
    private async Task<List<Finding>> FindUnfinishedTasks(int? skipChat)
    {
        // Every reply where Claude worked: chats with Claude directly, or A.L.I.C.E. asking Claude (her reply's
        // work log has the "Let Claude work on…" card). The log is a JSON column in Postgres, which can't be
        // searched as text in a query, so the check happens here.
        var candidates = await db.Messages
            .Where(m => m.ConversationId != skipChat
                        && (m.Role == Conversation.Claude || (m.Role == "alice" && m.AgentLog != null)))
            .Select(m => new { m.Id, m.ConversationId, m.Role, m.Text, Title = m.Conversation.Title, m.AgentLog })
            .ToListAsync();
        var claudeWork = candidates
            .Where(m => m.Role == Conversation.Claude || m.AgentLog!.Contains("Let Claude work on"))
            .ToList();
        var latestPerChat = claudeWork.GroupBy(m => m.ConversationId).Select(g => g.OrderBy(m => m.Id).Last());

        var findings = new List<Finding>();
        foreach (var m in latestPerChat.OrderByDescending(m => m.Id).Take(MaxUnfinishedCards))
        {
            bool stopped = m.Text.TrimEnd().EndsWith("*(stopped)*");
            bool failed = m.Role == Conversation.Claude
                          && (m.Text.StartsWith("Claude's task failed") || m.Text.StartsWith("Claude stopped with a problem"));
            if (!stopped && !failed)
                continue;
            string task = await db.Messages.Where(u => u.ConversationId == m.ConversationId && u.Id < m.Id && u.Role == "user")
                .OrderByDescending(u => u.Id).Select(u => u.Text).FirstOrDefaultAsync() ?? "";
            findings.Add(new Finding("", Finding.UnfinishedTasks, Finding.OpenChat,
                stopped ? "Claude stopped partway through a task" : "A Claude task failed",
                $"The task: “{TitleFrom(task)}”. Open the chat to pick it up again, or dismiss this.",
                [new FindingItem(m.ConversationId, m.Title)],
                Key: $"{Finding.UnfinishedTasks}:{m.Id}"));
        }
        return findings;
    }

    // The "## Questions I have" from A.L.I.C.E.'s journal entries that are over a week old: a reminder only
    // (code can't tell whether she brought one up in a chat since). One card per entry, newest first.
    private async Task<List<Finding>> FindJournalQuestions(DateTime nowUtc)
    {
        DateOnly before = DateOnly.FromDateTime(nowUtc).AddDays(-JournalQuestionDays);
        var entries = await db.JournalEntries.Where(j => j.Day <= before).OrderByDescending(j => j.Day).ToListAsync();
        var dismissed = (await db.DeweyDismissals.Select(d => d.Key).ToListAsync()).ToHashSet();
        return entries
            .Select(j => (Entry: j, Questions: JournalQuestionsIn(j.Text)))
            .Where(e => e.Questions.Count > 0 && !dismissed.Contains(JournalKey(e.Entry.Day)))
            .Take(MaxJournalCards)
            .Select(e => new Finding("", Finding.JournalQuestions, Finding.Note,
                $"Questions A.L.I.C.E. wrote on {e.Entry.Day:MMMM d}",
                "She may not have followed these up yet. Ask her about one, or dismiss this.",
                e.Questions.Select(q => new FindingItem(0, q)).ToList(),
                Key: JournalKey(e.Entry.Day)))
            .ToList();
    }

    private static string JournalKey(DateOnly day) => $"{Finding.JournalQuestions}:{day:yyyy-MM-dd}";

    // The bullet points under "## Questions I have" (JournalPrompt's heading), without the "- ".
    public static List<string> JournalQuestionsIn(string journal)
    {
        var questions = new List<string>();
        bool inSection = false;
        foreach (string raw in journal.Replace("\r\n", "\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("## "))
                inSection = line.Equals("## Questions I have", StringComparison.OrdinalIgnoreCase);
            else if (inSection && line.StartsWith("- ") && line.Length > 2)
                questions.Add(line[2..].Trim());
        }
        return questions;
    }

    // ---------- chats ----------

    // Chats where you wrote but nobody replied (e.g. the reply failed): one card for all of them.
    public static IEnumerable<Finding> FindUnansweredChats(List<ChatInfo> chats)
    {
        var unanswered = chats.Where(c => c.Replies == 0).ToList();
        if (unanswered.Count > 0)
            yield return new Finding("", Finding.UnansweredChats, Finding.DeleteChats,
                unanswered.Count == 1 ? "A chat nobody ever replied to" : $"{unanswered.Count} chats nobody ever replied to",
                "Delete them? This can't be undone. Facts A.L.I.C.E. saved from them are kept.",
                unanswered.Select(c => new FindingItem(c.Id, c.Title)).ToList());
    }

    // Several chats with the same name: number them by age, "hey (1)", "hey (2)"…, so you can tell them apart.
    public static IEnumerable<Finding> FindDuplicateTitles(List<ChatInfo> chats) =>
        chats.Where(c => c.Replies > 0 && c.Title.Trim().Length > 0)
            .GroupBy(c => c.Title.Trim().ToLowerInvariant())
            .Where(g => g.Count() > 1)
            .Select(g => new Finding("", Finding.DuplicateTitles, Finding.RenameChats,
                $"{g.Count()} chats are all called “{g.First().Title.Trim()}”",
                "Number them, oldest first, so you can tell them apart.",
                g.Select((c, n) => new FindingItem(c.Id, c.Title, Numbered(c.Title, n + 1))).ToList()));

    // Chats without a name: named after the start of their first message, like new chats are.
    public static IEnumerable<Finding> FindUntitledChats(List<ChatInfo> chats)
    {
        var untitled = chats.Where(c => c.Title.Trim().Length == 0 && !string.IsNullOrWhiteSpace(c.FirstMessage)).ToList();
        if (untitled.Count > 0)
            yield return new Finding("", Finding.UntitledChats, Finding.RenameChats,
                untitled.Count == 1 ? "A chat without a name" : $"{untitled.Count} chats without a name",
                "Name them after their first message.",
                untitled.Select(c => new FindingItem(c.Id, c.Title, TitleFrom(c.FirstMessage!))).ToList());
    }

    // "hey" → "hey (2)"; keeps titles within the 100-character limit.
    public static string Numbered(string title, int n)
    {
        string suffix = $" ({n})";
        string t = title.Trim();
        int room = Controllers.ConversationsController.MaxTitleLength - suffix.Length;
        return (t.Length <= room ? t : t[..room]) + suffix;
    }

    public static string TitleFrom(string message)
    {
        string text = string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= 50 ? text : text[..50] + "…";
    }

    // A few lines for D.E.W.E.Y. to read, so he can comment on what was found (the cards are the real details).
    public static string Summary(List<Finding> findings) =>
        findings.Count == 0
            ? "Inspection result: everything is in order. Nothing to fix."
            : "Inspection result (each one is shown to the user as a card to approve or skip):\n" +
              string.Join("\n", findings.Select(f => "- " + f.Title));
}
