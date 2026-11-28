using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Brain;

// One thing DEWEY's inspection found, shown as a card in his reply with Approve / Skip.
// - Kind: what was found (see the constants below). Action: what Approve does.
// - Items: the facts or chats it's about, with their text AT INSPECTION TIME. Approve checks they haven't
//   changed since; if they have, nothing happens and you're asked to inspect again.
// - Suggestion: the proposed new text (merged fact), editable on the card before you approve.
// - State: "open", "done" or "skipped"; Result: what happened when you approved.
// - Command: disk cards only, the commands for YOU to run (D.E.W.E.Y. never deletes files himself).
public record Finding(
    string Id, string Kind, string Action, string Title, string Detail,
    List<FindingItem> Items, string? Suggestion = null, string State = "open", string? Result = null,
    string? Command = null)
{
    [JsonPropertyName("type")] public string Type => "finding";   // how it travels as a chat event

    public const string DuplicateFacts = "duplicate_facts";   // the same fact saved more than once
    public const string SimilarFacts = "similar_facts";       // two facts that seem to be about the same thing
    public const string UnansweredChats = "unanswered_chats"; // chats where nobody ever replied
    public const string DuplicateTitles = "duplicate_titles"; // several chats with the same name
    public const string UntitledChats = "untitled_chats";     // chats without a name
    public const string UnusedModels = "unused_models";       // Ollama models nothing uses (DeweyDiskCheck)
    public const string OldTrainingFiles = "old_training_files"; // full-size copies of old versions (DeweyDiskCheck)

    public const string DeleteFacts = "delete_facts";   // delete every item except the first
    public const string MergeFacts = "merge_facts";     // first item gets Suggestion, the others are deleted
    public const string DeleteChats = "delete_chats";   // delete every item (permanent)
    public const string RenameChats = "rename_chats";   // each item gets its NewText
    public const string CheckRemoved = "check_removed"; // you removed them yourself: check they're gone
}

// Id = the fact's or chat's id (0 for disk items); Text = its fact, title, or model/file name;
// NewText = its new title (renames only); Size = how big it is (disk items only, e.g. "5.0 GB").
public record FindingItem(int Id, string Text, string? NewText = null, string? Size = null);

// DEWEY's inspection: plain code, no AI, so it can't imagine problems or miss obvious ones.
// It only FINDS things; nothing changes until you approve a card (DeweyFixes applies it).
// disk: the disk report (DeweyDiskCheck); null = memory and chats only (as in tests).
public class DeweyInspector(AliceDbContext db, DeweyDiskCheck? disk = null)
{
    // At most this many cards per inspection, so a very messy database doesn't flood the chat.
    public const int MaxFindings = 20;

    // skipChat: the DEWEY chat doing the inspecting (it would otherwise count as an unanswered chat
    // while his reply is being written).
    public async Task<List<Finding>> Inspect(int? skipChat = null)
    {
        var memories = await db.Memories.OrderBy(m => m.Id).Select(m => new FindingItem(m.Id, m.Fact, null)).ToListAsync();
        var chats = await db.Conversations
            .Where(c => c.Id != skipChat)
            .OrderBy(c => c.Id)
            .Select(c => new ChatInfo(c.Id, c.Title, c.Messages.Count(m => m.Role != "user" && m.Role != "memory"),
                c.Messages.OrderBy(m => m.Id).Select(m => m.Text).FirstOrDefault()))
            .ToListAsync();

        var findings = new List<Finding>();
        findings.AddRange(FindDuplicateFacts(memories));
        findings.AddRange(FindSimilarFacts(memories));
        if (disk is not null)
            findings.AddRange(await disk.Inspect());   // before the chats: a few cards, but the biggest win
        findings.AddRange(FindUnansweredChats(chats));
        findings.AddRange(FindDuplicateTitles(chats));
        findings.AddRange(FindUntitledChats(chats));
        return findings.Take(MaxFindings).Select((f, i) => f with { Id = $"f{i + 1}" }).ToList();
    }

    public record ChatInfo(int Id, string Title, int Replies, string? FirstMessage);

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
                string joined = a.Text.TrimEnd('.', ' ') + "; " + b.Text.TrimEnd('.', ' ');
                yield return new Finding("", Finding.SimilarFacts, Finding.MergeFacts,
                    "These two facts look like the same subject",
                    $"Both mention: {string.Join(", ", shared)}. Combine them into one fact (edit it first if you like).",
                    [a, b], joined.Length <= MemoryService.MaxFactLength ? joined : a.Text);
            }
    }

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

    // A few lines for DEWEY to read, so he can comment on what was found (the cards are the real details).
    public static string Summary(List<Finding> findings) =>
        findings.Count == 0
            ? "Inspection result: everything is in order. Nothing to fix."
            : "Inspection result (each one is shown to the user as a card to approve or skip):\n" +
              string.Join("\n", findings.Select(f => "- " + f.Title));
}
