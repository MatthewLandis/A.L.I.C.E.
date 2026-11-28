using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Brain;

// Thrown when a card can't be answered (already answered, not found…); the message says why.
public class FindingException(string reason) : Exception(reason);

// Applies one of DEWEY's cards when you approve it (or marks it skipped). Before changing anything it checks
// that the facts or chats are still exactly as they were at inspection: if anything changed, nothing happens.
// The card's new state and result are saved in his reply (Message.AgentLog), so a reopened chat shows them,
// including the old wording of any fact that was merged or deleted.
// disk: checks disk cards (DeweyDiskCheck); null = no disk cards (as in tests).
public class DeweyFixes(AliceDbContext db, MemoryService memory, DeweyDiskCheck? disk = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // approve = false: Skip, which also means "not a problem, don't show this again" (saved as a DeweyDismissal).
    // text: the fact as you edited it (merge, conflict and out-of-date cards).
    // choice: which button, on cards with several: conflict cards "keep_first", "keep_second" or "combine";
    // out-of-date cards "confirm" (still true), "edit" or "delete".
    public async Task<Finding> Answer(int messageId, string findingId, bool approve, string? text, string? choice = null)
    {
        Message reply = await db.Messages.FirstOrDefaultAsync(m => m.Id == messageId && m.Role == Conversation.Dewey)
            ?? throw new FindingException("That isn't one of D.E.W.E.Y.'s replies.");
        JsonArray log = JsonNode.Parse(reply.AgentLog ?? "[]") as JsonArray ?? [];
        int index = log.ToList().FindIndex(e => e?["type"]?.GetValue<string>() == "finding" && e["id"]?.GetValue<string>() == findingId);
        if (index < 0)
            throw new FindingException("That card isn't in this reply.");
        Finding finding = log[index].Deserialize<Finding>(Json)!;
        if (finding.State != "open")
            throw new FindingException("That card was already answered.");

        if (approve)
            finding = finding with { State = "done", Result = await Apply(finding, text, choice) };
        else
        {
            finding = finding with { State = "skipped" };
            string key = DeweyInspector.KeyOf(finding);
            if (!await db.DeweyDismissals.AnyAsync(d => d.Key == key))
                db.DeweyDismissals.Add(new DeweyDismissal { Key = key });
        }
        log[index] = JsonSerializer.SerializeToNode(finding, Json);
        reply.AgentLog = log.ToJsonString();
        await db.SaveChangesAsync();
        return finding;
    }

    private async Task<string> Apply(Finding f, string? text, string? choice) => f.Action switch
    {
        Finding.DeleteFacts => await DeleteCopies(f),
        Finding.MergeFacts => await Merge(f, (text ?? f.Suggestion ?? "").Trim()),
        Finding.ResolveConflict => choice switch
        {
            "keep_first" => await KeepOne(f, keep: 0),
            "keep_second" => await KeepOne(f, keep: 1),
            "combine" => await Merge(f, (text ?? f.Suggestion ?? "").Trim()),
            _ => throw new FindingException("Choose which fact to keep, or combine them."),
        },
        Finding.ReviewFact => await Review(f, choice, (text ?? "").Trim()),
        Finding.OpenChat or Finding.Note => throw new FindingException("This card is a reminder: open the chat, or dismiss it."),
        Finding.DeleteChats => await DeleteChats(f),
        Finding.RenameChats => await RenameChats(f),
        Finding.CheckRemoved when disk is not null => await disk.CheckRemoved(f),
        _ => throw new FindingException("D.E.W.E.Y. doesn't know how to do that."),
    };

    private async Task<string> DeleteCopies(Finding f)
    {
        await RequireFactsUnchanged(f.Items);
        foreach (FindingItem copy in f.Items.Skip(1))
            await memory.DeleteFromUser(copy.Id);
        return $"Kept [{f.Items[0].Id}] and deleted {f.Items.Count - 1} cop{(f.Items.Count == 2 ? "y" : "ies")}.";
    }

    // A conflict card: keep one fact, delete the other. The deleted one's wording goes in the result.
    private async Task<string> KeepOne(Finding f, int keep)
    {
        await RequireFactsUnchanged(f.Items);
        FindingItem kept = f.Items[keep], dropped = f.Items[1 - keep];
        await memory.DeleteFromUser(dropped.Id);
        return $"Kept [{kept.Id}] and deleted [{dropped.Id}] “{dropped.Text}”.";
    }

    // An out-of-date card: still true (remember that, so he doesn't ask again for a while), edit, or delete.
    private async Task<string> Review(Finding f, string? choice, string text)
    {
        await RequireFactsUnchanged(f.Items);
        FindingItem fact = f.Items[0];
        switch (choice)
        {
            case "confirm":
                await SetConfirmed(fact.Id);
                return "Still true. Noted: he won't ask about it again for a while.";
            case "edit":
                if (MemoryService.Normalize(text) == MemoryService.Normalize(fact.Text))
                    goto case "confirm";
                string? problem = await memory.EditFromUser(fact.Id, text);
                if (problem is not null)
                    throw new FindingException(problem);
                await SetConfirmed(fact.Id);
                return $"Updated to “{text}”. Before: “{fact.Text}”.";
            case "delete":
                await memory.DeleteFromUser(fact.Id);
                return $"Deleted [{fact.Id}] “{fact.Text}”.";
            default:
                throw new FindingException("Choose Still true, Edit or Delete.");
        }
    }

    private async Task SetConfirmed(int id)
    {
        Memory memoryRow = await db.Memories.FindAsync(id) ?? throw new FindingException("That fact is gone.");
        memoryRow.ConfirmedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    // The first fact gets the merged text, the second is deleted. Their old wording goes in the result.
    private async Task<string> Merge(Finding f, string merged)
    {
        if (f.Items.Count != 2)
            throw new FindingException("A merge needs exactly two facts.");
        await RequireFactsUnchanged(f.Items);
        FindingItem a = f.Items[0], b = f.Items[1];
        string before = $"Before: [{a.Id}] “{a.Text}” and [{b.Id}] “{b.Text}”.";

        if (MemoryService.Normalize(merged) == MemoryService.Normalize(b.Text))
        {
            await memory.DeleteFromUser(a.Id);   // you kept the second one's wording: just drop the first
            return $"Kept [{b.Id}] as it was and deleted [{a.Id}]. {before}";
        }
        // Update first, so the merged information exists before anything is deleted.
        string? problem = await memory.EditFromUser(a.Id, merged);
        if (problem is not null)
            throw new FindingException(problem);
        await memory.DeleteFromUser(b.Id);
        return $"Merged into [{a.Id}]: “{merged}”. {before}";
    }

    private async Task<string> DeleteChats(Finding f)
    {
        var ids = f.Items.Select(i => i.Id).ToList();
        var chats = await db.Conversations.Where(c => ids.Contains(c.Id))
            .Select(c => new { Chat = c, Replies = c.Messages.Count(m => m.Role != "user" && m.Role != "memory") })
            .ToListAsync();
        // Only chats that are still there, still have the same name, and still have no reply.
        var still = chats.Where(c => c.Replies == 0 && f.Items.Any(i => i.Id == c.Chat.Id && i.Text == c.Chat.Title)).ToList();
        if (still.Count != f.Items.Count)
            throw new FindingException("Some of these chats changed since the inspection. Inspect again.");
        db.Conversations.RemoveRange(still.Select(c => c.Chat));
        await db.SaveChangesAsync();
        return $"Deleted {still.Count} chat{(still.Count == 1 ? "" : "s")}.";
    }

    private async Task<string> RenameChats(Finding f)
    {
        var ids = f.Items.Select(i => i.Id).ToList();
        var chats = await db.Conversations.Where(c => ids.Contains(c.Id)).ToListAsync();
        if (chats.Count != f.Items.Count || f.Items.Any(i => chats.First(c => c.Id == i.Id).Title != i.Text))
            throw new FindingException("Some of these chats changed since the inspection. Inspect again.");
        foreach (FindingItem item in f.Items)
            chats.First(c => c.Id == item.Id).Title = item.NewText ?? item.Text;
        await db.SaveChangesAsync();
        return $"Renamed {chats.Count} chat{(chats.Count == 1 ? "" : "s")}.";
    }

    private async Task RequireFactsUnchanged(List<FindingItem> items)
    {
        var ids = items.Select(i => i.Id).ToList();
        var now = await db.Memories.Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Fact);
        if (items.Any(i => !now.TryGetValue(i.Id, out string? fact) || fact != i.Text))
            throw new FindingException("These facts changed since the inspection. Inspect again.");
    }
}
