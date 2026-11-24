using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Brain;

// Runs ALICE's memory tools against Postgres: save, update, forget (and erase), and clean-up.
// Also used by the Memory page (MemoriesController) to edit and delete facts.
// One instance per request.
public partial class MemoryService(AliceDbContext db, IMemoryAI ai, IHistorySearch history, ILogger<MemoryService> logger)
{
    // A memory is one short sentence; anything longer is refused.
    public const int MaxFactLength = 300;

    // How many stored messages erase will check at most (each is sent to OpenAI to be redacted).
    public const int MaxEraseCandidates = 20;

    // Set by ChatPipeline before ALICE runs: which chat this is, and your message's Id
    // (saved on new facts as their source).
    public int ConversationId { get; set; }
    public int? SourceMessageId { get; set; }

    // Notes about changes made during this request, saved into the conversation as "[memory] ..." lines.
    public List<string> Notes { get; } = [];

    // Facts saved or updated in this request. The clean-up only runs if one of them shares
    // key words with another fact (see ShouldCleanup).
    public List<string> ChangedFacts { get; } = [];

    // ---------- the three tools ----------

    public async Task<string> Save(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        string fact = (json.RootElement.GetProperty("fact").GetString() ?? "").Trim();

        string? problem = CheckFact(fact, "saved");
        if (problem is not null)
            return problem;

        // Already remembered? Then don't save it twice (this also makes retries safe).
        Memory? existing = await FindSameFact(fact);
        if (existing is not null)
            return $"Already remembered as [{existing.Id}]. Nothing new saved.";

        db.Memories.Add(new Memory { Fact = fact, MessageId = SourceMessageId });
        await db.SaveChangesAsync();
        Notes.Add($"Saved memory: \"{fact}\"");
        ChangedFacts.Add(fact);
        return "Saved.";
    }

    public async Task<string> Update(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        int id = json.RootElement.GetProperty("id").GetInt32();
        string fact = (json.RootElement.GetProperty("fact").GetString() ?? "").Trim();

        string? problem = await UpdateFact(id, fact);
        if (problem is not null)
            return problem;

        Notes.Add($"Updated memory [{id}] to: \"{fact}\"");
        ChangedFacts.Add(fact);
        return "Updated.";
    }

    public async Task<string> Forget(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        int id = json.RootElement.GetProperty("id").GetInt32();
        bool erase = json.RootElement.GetProperty("erase").GetBoolean();

        Memory? memory = await db.Memories.FindAsync(id);
        if (memory is null)
            return $"Nothing forgotten: there is no memory [{id}].";

        string fact = memory.Fact;
        int? sourceId = memory.MessageId;
        db.Memories.Remove(memory);
        await db.SaveChangesAsync();

        string erased = erase ? await EraseEverywhere(fact, sourceId) : "";

        // On purpose, the note does NOT repeat what was forgotten.
        Notes.Add($"Forgot memory [{id}]{(erase ? " and erased it from stored messages" : "")}. Do not bring up what it said again.");
        return "Forgotten." + erased;
    }

    // erase_history: erase information from stored messages even if it was never saved as a fact.
    public async Task<string> EraseHistory(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        string information = (json.RootElement.GetProperty("information").GetString() ?? "").Trim();
        if (information.Length == 0)
            return "Nothing erased: no information was given.";

        string report = await EraseEverywhere(information, sourceId: null);
        Notes.Add("Erased some information from stored messages at the user's request. Do not bring it up again.");
        return "Done." + report;
    }

    // ---------- the Memory page (edits made by the user, not by ALICE) ----------

    public Task<string?> EditFromUser(int id, string fact) => UpdateFact(id, fact.Trim());

    public async Task<bool> DeleteFromUser(int id)
    {
        Memory? memory = await db.Memories.FindAsync(id);
        if (memory is null)
            return false;
        db.Memories.Remove(memory);
        await db.SaveChangesAsync();
        return true;
    }

    // ---------- erase: redact the fact from stored messages and summaries ----------

    private async Task<string> EraseEverywhere(string fact, int? sourceId)
    {
        // 1. Collect messages that might mention it: where it came from, the reply to that,
        //    and a full-text search over everything (including "[memory]" notes that quote it).
        var candidates = new Dictionary<int, Message>();
        if (sourceId is int sid && await db.Messages.FindAsync(sid) is Message source)
        {
            candidates[source.Id] = source;
            Message? reply = await db.Messages
                .Where(m => m.ConversationId == source.ConversationId && m.Id > sid && m.Role == "alice")
                .OrderBy(m => m.Id)
                .FirstOrDefaultAsync();
            if (reply is not null)
                candidates[reply.Id] = reply;
        }
        foreach (int id in await history.FindMentions(fact, MaxEraseCandidates))
        {
            if (candidates.Count >= MaxEraseCandidates) break;
            if (await db.Messages.FindAsync(id) is Message m)
                candidates[m.Id] = m;
        }

        // 2. Ask the model to replace only the revealing words with [erased], then apply its answer.
        //    Safety: only messages we sent can change, and only if the text really changed.
        List<Redaction> redactions = await ai.Redact(fact,
            candidates.Values.Select(m => new MessageText(m.Id, m.Text)).ToList());
        var changedConversations = new HashSet<int> { ConversationId };
        int redacted = 0;
        foreach (Redaction r in redactions)
        {
            if (!r.Changed || !candidates.TryGetValue(r.Id, out Message? message) || r.Text == message.Text)
                continue;
            message.Text = r.Text;
            // Its old embedding was made from the un-erased words and could still hint at them:
            // clear it, so the background job re-embeds the redacted text.
            message.Embedding = null;
            changedConversations.Add(message.ConversationId);
            redacted++;
        }

        // 2b. Your rewrites of her replies (for training her voice) in the chats that might mention it:
        //     the same treatment, so an erased fact can't come back through her training.
        var chats = candidates.Values.Select(m => m.ConversationId).Append(ConversationId).ToHashSet();
        var rewrites = await db.VoiceMarks
            .Where(v => v.Text != null && chats.Contains(v.Message.ConversationId))
            .Take(MaxEraseCandidates)
            .ToListAsync();
        int rewritesRedacted = 0;
        if (rewrites.Count > 0)
        {
            var byId = rewrites.ToDictionary(v => v.Id);
            foreach (Redaction r in await ai.Redact(fact, rewrites.Select(v => new MessageText(v.Id, v.Text!)).ToList()))
            {
                if (r.Changed && byId.TryGetValue(r.Id, out VoiceMark? mark) && r.Text != mark.Text)
                {
                    mark.Text = r.Text;
                    mark.UpdatedAt = DateTime.UtcNow;
                    rewritesRedacted++;
                }
            }
        }

        // 3. Rewrite the summaries of every chat that had a redacted message (and this chat).
        int summaries = 0;
        foreach (int conversationId in changedConversations)
        {
            Conversation? conversation = await db.Conversations.FindAsync(conversationId);
            if (string.IsNullOrWhiteSpace(conversation?.Summary))
                continue;
            conversation.Summary = await ai.EraseFromSummary(conversation.Summary, fact);
            summaries++;
        }
        await db.SaveChangesAsync();

        logger.LogInformation("Erase: checked {Checked} message(s), redacted {Redacted}, rewrote {Summaries} summary(ies).",
            candidates.Count, redacted, summaries);

        string report = $" Erased it from {redacted} of {candidates.Count} checked stored message(s) and {summaries} summary(ies).";
        if (rewritesRedacted > 0)
            report += $" Also erased it from {rewritesRedacted} of the user's rewrites of your replies.";
        if (candidates.Count >= MaxEraseCandidates)
            report += $" Only the {MaxEraseCandidates} most likely messages were checked, so other mentions may remain.";
        return report;
    }

    // ---------- clean-up: merge overlapping facts (carefully) ----------

    public async Task RunCleanupIfNeeded()
    {
        if (ChangedFacts.Count == 0)
            return;

        var memories = await db.Memories.OrderBy(m => m.Id).ToListAsync();
        if (!ShouldCleanup(ChangedFacts, memories.Select(m => m.Fact).ToList()))
            return;   // nothing overlaps: skip the extra OpenAI call

        try
        {
            List<MemoryChange> changes = await ai.SuggestCleanup(memories);
            string? rejected = ValidateCleanup(changes, memories.Select(m => m.Id).ToHashSet());
            if (rejected is not null)
            {
                logger.LogWarning("Memory clean-up ignored: {Reason}", rejected);
                return;
            }

            var byId = memories.ToDictionary(m => m.Id);
            // Updates first, so merged information exists before the duplicate is removed.
            foreach (MemoryChange change in changes.Where(c => c.Action == "update"))
            {
                if (await UpdateFact(change.Id, change.Fact.Trim()) is null)
                    Notes.Add($"Memory clean-up: updated memory [{change.Id}] to: \"{change.Fact.Trim()}\"");
            }
            foreach (MemoryChange change in changes.Where(c => c.Action == "forget"))
            {
                db.Memories.Remove(byId[change.Id]);
                Notes.Add($"Memory clean-up: merged memory [{change.Id}] into another fact.");
            }
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // A failed clean-up is not a problem: the facts stay as they were.
            logger.LogWarning(ex, "Memory clean-up failed; facts left unchanged.");
        }
    }

    // Cheap check before spending an OpenAI call: does a changed fact share a key word with another fact?
    // Words that are in most facts (like the user's name) don't count: "common" means in more than
    // half of the facts AND in at least 3 of them (so two facts about "rocks" still count as overlapping).
    public static bool ShouldCleanup(IReadOnlyList<string> changedFacts, IReadOnlyList<string> allFacts)
    {
        if (allFacts.Count < 2)
            return false;

        var wordSets = allFacts.Select(KeyWords).ToList();
        var common = wordSets.SelectMany(w => w)
            .GroupBy(w => w)
            .Where(g => g.Count() >= 3 && g.Count() > allFacts.Count / 2.0)
            .Select(g => g.Key)
            .ToHashSet();

        foreach (string changed in changedFacts)
        {
            var mine = KeyWords(changed).Except(common).ToHashSet();
            int othersSharing = allFacts.Count(f =>
                Normalize(f) != Normalize(changed) && KeyWords(f).Overlaps(mine));
            if (othersSharing > 0)
                return true;
        }
        return false;
    }

    // Checks the model's suggestions before anything is applied. Returns null if OK, or why not.
    // Rules: ids must exist; a fact may only disappear by being merged (each "forget" needs an
    // "update" in the same answer); never remove more than half of the facts at once.
    public static string? ValidateCleanup(IReadOnlyList<MemoryChange> changes, IReadOnlySet<int> existingIds)
    {
        if (changes.Any(c => !existingIds.Contains(c.Id)))
            return "it named a fact that doesn't exist";
        if (changes.Any(c => c.Action != "update" && c.Action != "forget"))
            return "it used an unknown action";

        int forgets = changes.Count(c => c.Action == "forget");
        int updates = changes.Count(c => c.Action == "update");
        if (forgets > updates)
            return "it tried to delete facts without merging them into another fact";
        if (forgets > existingIds.Count / 2)
            return "it tried to remove more than half of the facts";
        if (changes.Any(c => c.Action == "forget" && changes.Any(u => u.Action == "update" && u.Id == c.Id)))
            return "it tried to update and forget the same fact";
        return null;
    }

    // ---------- helpers ----------

    private static string? CheckFact(string fact, string verb)
    {
        if (fact.Length == 0)
            return $"Nothing {verb}: the fact was empty.";
        if (fact.Length > MaxFactLength)
            return $"Nothing {verb}: a fact must be one short sentence (at most {MaxFactLength} characters).";
        return null;
    }

    // Shared by update_memory, the clean-up and the Memory page. Returns null on success, or what went wrong.
    private async Task<string?> UpdateFact(int id, string fact)
    {
        string? problem = CheckFact(fact, "updated");
        if (problem is not null)
            return problem;

        Memory? memory = await db.Memories.FindAsync(id);
        if (memory is null)
            return $"Nothing updated: there is no memory [{id}].";

        // Would this turn it into a copy of a DIFFERENT fact? Then suggest forgetting this one instead.
        Memory? existing = await FindSameFact(fact);
        if (existing is not null && existing.Id != id)
            return $"Nothing updated: that is already remembered as [{existing.Id}]. Use forget_memory on [{id}] if it is a duplicate.";

        memory.Fact = fact;
        await db.SaveChangesAsync();
        return null;
    }

    // Finds a memory with the same wording, ignoring upper/lower case, extra spaces and a final period.
    private async Task<Memory?> FindSameFact(string fact)
    {
        string wanted = Normalize(fact);
        var all = await db.Memories.ToListAsync();   // SELECT * FROM "Memories"
        return all.FirstOrDefault(m => Normalize(m.Fact) == wanted);
    }

    public static string Normalize(string text) =>
        string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .TrimEnd('.', '!')
            .ToLowerInvariant();

    // The meaningful words of a fact: lowercase, 4+ letters, without "'s" and without filler words.
    // The first word is skipped: facts are written about the user ("Matthew likes...", "User's dog..."),
    // so it's the subject, not the topic.
    public static HashSet<string> KeyWords(string text) =>
        Word().Matches(text.ToLowerInvariant())
            .Skip(1)
            .Select(m => m.Value.EndsWith("'s") ? m.Value[..^2] : m.Value)
            .Where(w => w.Length >= 4 && !StopWords.Contains(w))
            .ToHashSet();

    private static readonly HashSet<string> StopWords =
        ["user", "users", "that", "this", "with", "from", "they", "their", "have", "likes", "like", "is", "about", "very", "really"];

    [GeneratedRegex(@"[a-z0-9']+")]
    private static partial Regex Word();
}
