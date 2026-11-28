using System.Text.Json;
using System.Text.Json.Nodes;

namespace ALICE.Server.Services;

// What Undo did, as the worker reports it.
public record UndoResult(List<string> Restored, List<string> Removed, List<UndoSkip> Skipped);
public record UndoSkip(string File, string Reason);

// After Undo: the reply that had Claude's changes is updated, so the chat still shows "undone" after a
// reload (an "undone" event in its AgentLog), and ALICE herself knows the files were put back (a note at
// the end of her reply's text, which she reads in later turns).
public static class UndoNotes
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    // The JSON to find the message: an AgentLog list containing { "type": "undo_available", "id": ... }.
    public static string FindPattern(string undoId) =>
        JsonSerializer.Serialize(new[] { new { type = "undo_available", id = undoId } });

    public static (string AgentLog, string Text) Apply(string? agentLog, string text, string undoId, UndoResult result)
    {
        JsonArray log = agentLog is null ? [] : JsonNode.Parse(agentLog)!.AsArray();
        log.Add(JsonSerializer.SerializeToNode(new { type = "undone", id = undoId, result.Restored, result.Removed, result.Skipped }, WebJson));
        return (log.ToJsonString(), text + "\n\n" + Summary(result));
    }

    // e.g. "↩ Claude's file changes were undone: restored chat.css; removed new.ts."
    public static string Summary(UndoResult r)
    {
        var parts = new List<string>();
        if (r.Restored.Count > 0) parts.Add("restored " + string.Join(", ", r.Restored));
        if (r.Removed.Count > 0) parts.Add("removed " + string.Join(", ", r.Removed));
        if (r.Skipped.Count > 0) parts.Add("left alone " + string.Join(", ", r.Skipped.Select(s => $"{s.File} ({s.Reason})")));
        return parts.Count == 0
            ? "*↩ Undo: nothing needed to change.*"
            : $"*↩ The user undid Claude's file changes from this reply: {string.Join("; ", parts)}.*";
    }
}
