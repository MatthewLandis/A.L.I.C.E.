using System.Text.Json;
using ALICE.Server.Services;

namespace ALICE.Server.Tests;

public class UndoNotesTests
{
    private const string Id = "3f2a1c4e-0000-4000-8000-000000000001";

    [Fact]
    public void Marks_the_reply_undone_and_tells_ALICE()
    {
        string log = $$"""[{"type":"file_change","file":"chat.css"},{"type":"undo_available","id":"{{Id}}","files":[]}]""";
        var result = new UndoResult(["chat.css"], ["new.ts"], [new UndoSkip("x.ts", "changed again")]);

        var (newLog, newText) = UndoNotes.Apply(log, "Done, I made it red.", Id, result);

        JsonElement last = JsonDocument.Parse(newLog).RootElement.EnumerateArray().Last();
        Assert.Equal("undone", last.GetProperty("type").GetString());
        Assert.Equal(Id, last.GetProperty("id").GetString());
        Assert.Equal("chat.css", last.GetProperty("restored")[0].GetString());   // camelCase, like the other events
        Assert.StartsWith("Done, I made it red.\n\n*↩ The user undid", newText);
        Assert.Contains("restored chat.css", newText);
        Assert.Contains("removed new.ts", newText);
        Assert.Contains("left alone x.ts (changed again)", newText);
    }

    [Fact]
    public void The_search_pattern_matches_the_event_shape()
    {
        Assert.Equal($$"""[{"type":"undo_available","id":"{{Id}}"}]""", UndoNotes.FindPattern(Id));
    }
}
