using System.Text.Json;
using ALICE.Server.Brain;
using ALICE.Server.Data;

namespace ALICE.Server.Tests;

// D.E.W.E.Y.'s inspection (finds things, changes nothing) and his cards (change things only when approved).
public class DeweyInspectionTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static Conversation Chat(AliceDbContext db, string title, bool replied = true)
    {
        var chat = new Conversation { Title = title };
        db.Conversations.Add(chat);
        db.SaveChanges();
        db.Messages.Add(new Message { ConversationId = chat.Id, Role = "user", Text = title.Length > 0 ? title : "what's for dinner?" });
        if (replied)
            db.Messages.Add(new Message { ConversationId = chat.Id, Role = "alice", Text = "ok" });
        db.SaveChanges();
        return chat;
    }

    // Saves a D.E.W.E.Y. reply holding these cards, like the pipeline does, and returns its id.
    private static int Reply(AliceDbContext db, List<Finding> findings)
    {
        var chat = new Conversation { Title = "Inspect", Agent = Conversation.Dewey };
        db.Conversations.Add(chat);
        db.SaveChanges();
        var reply = new Message
        {
            ConversationId = chat.Id, Role = Conversation.Dewey, Text = "CLUTTER!",
            AgentLog = JsonSerializer.Serialize(findings.Select(f => JsonSerializer.SerializeToElement(f, Json)), Json),
        };
        db.Messages.Add(reply);
        db.SaveChanges();
        return reply.Id;
    }

    private static DeweyFixes Fixes(AliceDbContext db) => new(db, Test.Memory(db));

    [Fact]
    public async Task A_tidy_database_has_nothing_to_report()
    {
        using var db = Test.Db();
        db.Memories.AddRange(new Memory { Fact = "User's dog is named Biscuit" }, new Memory { Fact = "User hates mushrooms" });
        Chat(db, "hey");
        Chat(db, "rocks");

        Assert.Empty(await new DeweyInspector(db).Inspect());
        Assert.Contains("everything is in order", DeweyInspector.Summary([]));
    }

    [Fact]
    public async Task It_finds_duplicate_and_similar_facts()
    {
        using var db = Test.Db();
        db.Memories.AddRange(
            new Memory { Fact = "User hates mushrooms" },
            new Memory { Fact = "user hates mushrooms." },              // the same fact again
            new Memory { Fact = "User's dog is named Biscuit" },
            new Memory { Fact = "User's dog Biscuit is a beagle" });    // same subject
        await db.SaveChangesAsync();

        var findings = await new DeweyInspector(db).Inspect();

        Finding dup = Assert.Single(findings, f => f.Kind == Finding.DuplicateFacts);
        Assert.Equal(["User hates mushrooms", "user hates mushrooms."], dup.Items.Select(i => i.Text));
        Finding similar = Assert.Single(findings, f => f.Kind == Finding.SimilarFacts);
        Assert.Equal("User's dog is named Biscuit; User's dog Biscuit is a beagle", similar.Suggestion);
        Assert.Equal(["f1", "f2"], findings.Select(f => f.Id));
    }

    [Fact]
    public async Task It_finds_unanswered_chats_duplicate_names_and_untitled_chats_but_not_its_own_chat()
    {
        using var db = Test.Db();
        Chat(db, "hey");
        Chat(db, "Hey ");
        Chat(db, "no reply here", replied: false);
        Conversation untitled = Chat(db, "");
        Conversation mine = Chat(db, "Inspect", replied: false);   // D.E.W.E.Y.'s chat, still writing his reply

        var findings = await new DeweyInspector(db).Inspect(skipChat: mine.Id);

        Finding unanswered = Assert.Single(findings, f => f.Kind == Finding.UnansweredChats);
        Assert.Equal(["no reply here"], unanswered.Items.Select(i => i.Text));
        Finding titles = Assert.Single(findings, f => f.Kind == Finding.DuplicateTitles);
        Assert.Equal(["hey (1)", "Hey (2)"], titles.Items.Select(i => i.NewText));
        Finding noName = Assert.Single(findings, f => f.Kind == Finding.UntitledChats);
        Assert.Equal(untitled.Id, noName.Items[0].Id);
    }

    [Fact]
    public async Task Nothing_changes_until_a_card_is_approved_and_skip_changes_nothing()
    {
        using var db = Test.Db();
        db.Memories.AddRange(new Memory { Fact = "User hates mushrooms" }, new Memory { Fact = "User hates mushrooms" });
        await db.SaveChangesAsync();
        var findings = await new DeweyInspector(db).Inspect();
        int reply = Reply(db, findings);
        Assert.Equal(2, db.Memories.Count());   // inspecting changed nothing

        Finding skipped = await Fixes(db).Answer(reply, "f1", approve: false, text: null);

        Assert.Equal("skipped", skipped.State);
        Assert.Equal(2, db.Memories.Count());
        await Assert.ThrowsAsync<FindingException>(() => Fixes(db).Answer(reply, "f1", approve: true, text: null));   // already answered
    }

    [Fact]
    public async Task Approving_a_duplicate_keeps_the_oldest_and_is_saved_on_the_card()
    {
        using var db = Test.Db();
        db.Memories.AddRange(new Memory { Fact = "User hates mushrooms" }, new Memory { Fact = "user hates mushrooms." });
        await db.SaveChangesAsync();
        int reply = Reply(db, await new DeweyInspector(db).Inspect());

        Finding done = await Fixes(db).Answer(reply, "f1", approve: true, text: null);

        Assert.Equal("User hates mushrooms", Assert.Single(db.Memories).Fact);
        Assert.Equal("done", done.State);
        Assert.Contains("deleted 1 copy", done.Result);
        string saved = db.Messages.Find(reply)!.AgentLog!;   // a reopened chat shows the answered card
        Assert.Contains("\"state\":\"done\"", saved);
    }

    [Fact]
    public async Task Approving_a_merge_uses_your_edited_text_and_keeps_the_old_wording_in_the_result()
    {
        using var db = Test.Db();
        db.Memories.AddRange(new Memory { Fact = "User's dog is named Biscuit" }, new Memory { Fact = "User's dog Biscuit is a beagle" });
        await db.SaveChangesAsync();
        int reply = Reply(db, await new DeweyInspector(db).Inspect());

        Finding done = await Fixes(db).Answer(reply, "f1", approve: true, text: "User's dog Biscuit is a beagle named after a cookie");

        Assert.Equal("User's dog Biscuit is a beagle named after a cookie", Assert.Single(db.Memories).Fact);
        Assert.Contains("“User's dog is named Biscuit”", done.Result);   // the old wording stays in the chat
    }

    [Fact]
    public async Task Nothing_happens_if_the_facts_changed_since_the_inspection()
    {
        using var db = Test.Db();
        db.Memories.AddRange(new Memory { Fact = "User hates mushrooms" }, new Memory { Fact = "User hates mushrooms" });
        await db.SaveChangesAsync();
        int reply = Reply(db, await new DeweyInspector(db).Inspect());
        db.Memories.First().Fact = "User loves mushrooms now";   // changed on the Memory page meanwhile
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<FindingException>(() => Fixes(db).Answer(reply, "f1", approve: true, text: null));

        Assert.Contains("Inspect again", ex.Message);
        Assert.Equal(2, db.Memories.Count());
    }

    [Fact]
    public async Task Approving_renames_and_deletes_chats_only_if_they_are_unchanged()
    {
        using var db = Test.Db();
        Chat(db, "hey");
        Chat(db, "hey");
        Conversation unanswered = Chat(db, "lost", replied: false);
        int reply = Reply(db, await new DeweyInspector(db).Inspect());
        // (the reply's own chat has a reply, so it isn't counted as unanswered)

        Finding deleted = await Fixes(db).Answer(reply, "f1", approve: true, text: null);
        Finding renamed = await Fixes(db).Answer(reply, "f2", approve: true, text: null);

        Assert.Equal("Deleted 1 chat.", deleted.Result);
        Assert.Null(db.Conversations.Find(unanswered.Id));
        Assert.Equal(["hey (1)", "hey (2)"], db.Conversations.Where(c => c.Title.StartsWith("hey")).OrderBy(c => c.Id).Select(c => c.Title));
        Assert.Equal("Renamed 2 chats.", renamed.Result);
    }

    [Theory]
    [InlineData("hey", 2, "hey (2)")]
    [InlineData("  spaced  ", 1, "spaced (1)")]
    public void Numbered_titles(string title, int n, string expected) =>
        Assert.Equal(expected, DeweyInspector.Numbered(title, n));
}
