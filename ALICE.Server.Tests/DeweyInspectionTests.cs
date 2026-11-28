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

    // ---------- phase 3 ----------

    [Fact]
    public async Task Skip_means_dont_show_again_until_something_changes()
    {
        using var db = Test.Db();
        Chat(db, "hey");
        Chat(db, "hey");
        int reply = Reply(db, await new DeweyInspector(db).Inspect());

        await Fixes(db).Answer(reply, "f1", approve: false, text: null);

        Assert.Empty(await new DeweyInspector(db).Inspect());   // not nagged again
        Chat(db, "hey");                                          // a third "hey": a new finding
        Assert.Single(await new DeweyInspector(db).Inspect());
    }

    [Fact]
    public async Task Contradicting_facts_become_a_conflict_card_and_the_rest_stay_merge_cards()
    {
        using var db = Test.Db();
        db.Memories.AddRange(
            new Memory { Fact = "User eats vegetarian food only" },
            new Memory { Fact = "User's favorite food is steak" },
            new Memory { Fact = "User's dog is named Biscuit" },
            new Memory { Fact = "User's dog Biscuit is a beagle" });
        await db.SaveChangesAsync();
        Task<bool> Judge(string a, string b) => Task.FromResult(a.Contains("vegetarian") || b.Contains("vegetarian"));

        var findings = await new DeweyInspector(db, conflicts: Judge).Inspect();

        Assert.Equal(Finding.ResolveConflict, Assert.Single(findings, f => f.Kind == Finding.ConflictingFacts).Action);
        Assert.Single(findings, f => f.Kind == Finding.SimilarFacts);
    }

    [Fact]
    public async Task If_his_model_cannot_answer_the_pairs_stay_merge_cards()
    {
        using var db = Test.Db();
        db.Memories.AddRange(new Memory { Fact = "User's dog is named Biscuit" }, new Memory { Fact = "User's dog Biscuit is a beagle" });
        await db.SaveChangesAsync();

        var findings = await new DeweyInspector(db, conflicts: (_, _) => throw new HttpRequestException("Ollama is off")).Inspect();

        Assert.Equal(Finding.SimilarFacts, Assert.Single(findings).Kind);
    }

    [Fact]
    public async Task Keep_one_of_two_conflicting_facts()
    {
        using var db = Test.Db();
        db.Memories.AddRange(new Memory { Fact = "User eats vegetarian food only" }, new Memory { Fact = "User's favorite food is steak" });
        await db.SaveChangesAsync();
        int reply = Reply(db, await new DeweyInspector(db, conflicts: (_, _) => Task.FromResult(true)).Inspect());

        Finding done = await Fixes(db).Answer(reply, "f1", approve: true, text: null, choice: "keep_second");

        Assert.Equal("User's favorite food is steak", Assert.Single(db.Memories).Fact);
        Assert.Contains("“User eats vegetarian food only”", done.Result);   // its wording stays on the card
    }

    [Fact]
    public async Task Time_bound_facts_are_checked_after_a_month_and_any_fact_after_a_year()
    {
        using var db = Test.Db();
        DateTime now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        db.Memories.AddRange(
            new Memory { Fact = "User is learning piano", CreatedAt = now.AddDays(-40) },          // time-bound, old enough
            new Memory { Fact = "User is currently in Spain", CreatedAt = now.AddDays(-5) },       // time-bound, too new
            new Memory { Fact = "User hates mushrooms", CreatedAt = now.AddDays(-100) },           // timeless, too new
            new Memory { Fact = "User's dog is named Biscuit", CreatedAt = now.AddDays(-400) },    // timeless, over a year
            new Memory { Fact = "User moved house in 2025", CreatedAt = now.AddDays(-35) },        // a year that's over
            new Memory { Fact = "User is studying for an exam", CreatedAt = now.AddDays(-90), ConfirmedAt = now.AddDays(-3) });
        await db.SaveChangesAsync();

        var stale = (await new DeweyInspector(db).Inspect(now: now)).Where(f => f.Kind == Finding.StaleFacts).ToList();

        Assert.Equal(["User is learning piano", "User's dog is named Biscuit", "User moved house in 2025"],
            stale.Select(f => f.Items[0].Text));
    }

    [Fact]
    public async Task Still_true_confirms_the_fact_so_it_is_not_asked_again()
    {
        using var db = Test.Db();
        db.Memories.Add(new Memory { Fact = "User is learning piano", CreatedAt = DateTime.UtcNow.AddDays(-40) });
        await db.SaveChangesAsync();
        int reply = Reply(db, await new DeweyInspector(db).Inspect());

        await Fixes(db).Answer(reply, "f1", approve: true, text: null, choice: "confirm");

        Assert.NotNull(db.Memories.Single().ConfirmedAt);
        Assert.Empty(await new DeweyInspector(db).Inspect());
    }

    [Fact]
    public async Task Edit_updates_an_out_of_date_fact()
    {
        using var db = Test.Db();
        db.Memories.Add(new Memory { Fact = "User is learning piano", CreatedAt = DateTime.UtcNow.AddDays(-40) });
        await db.SaveChangesAsync();
        int reply = Reply(db, await new DeweyInspector(db).Inspect());

        Finding done = await Fixes(db).Answer(reply, "f1", approve: true, text: "User plays piano", choice: "edit");

        Assert.Equal("User plays piano", db.Memories.Single().Fact);
        Assert.Contains("Before: “User is learning piano”", done.Result);
    }

    [Fact]
    public async Task A_stopped_claude_task_is_a_reminder_until_it_is_picked_up_again()
    {
        using var db = Test.Db();
        var chat = new Conversation { Title = "Clear button", Agent = Conversation.Claude };
        db.Conversations.Add(chat);
        await db.SaveChangesAsync();
        db.Messages.AddRange(
            new Message { ConversationId = chat.Id, Role = "user", Text = "Add a Clear button" },
            new Message { ConversationId = chat.Id, Role = Conversation.Claude, Text = "*(stopped)*" });
        await db.SaveChangesAsync();

        Finding f = Assert.Single(await new DeweyInspector(db).Inspect(), f => f.Kind == Finding.UnfinishedTasks);
        Assert.Equal(Finding.OpenChat, f.Action);
        Assert.Equal(chat.Id, f.Items[0].Id);
        Assert.Contains("Add a Clear button", f.Detail);

        db.Messages.AddRange(   // you went back and finished it
            new Message { ConversationId = chat.Id, Role = "user", Text = "continue" },
            new Message { ConversationId = chat.Id, Role = Conversation.Claude, Text = "Added it." });
        await db.SaveChangesAsync();
        Assert.DoesNotContain(await new DeweyInspector(db).Inspect(), f => f.Kind == Finding.UnfinishedTasks);
    }

    [Fact]
    public async Task Journal_questions_older_than_a_week_are_a_reminder()
    {
        using var db = Test.Db();
        DateTime now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        db.JournalEntries.AddRange(
            new JournalEntry { Day = new DateOnly(2026, 11, 15), Text = "## What happened\n- Talked.\n\n## Questions I have\n- Does he still play piano?\n- Why Bing?" },
            new JournalEntry { Day = new DateOnly(2026, 11, 26), Text = "## Questions I have\n- Too recent?" });
        await db.SaveChangesAsync();

        Finding f = Assert.Single(await new DeweyInspector(db).Inspect(now: now), f => f.Kind == Finding.JournalQuestions);
        Assert.Equal(["Does he still play piano?", "Why Bing?"], f.Items.Select(i => i.Text));
        Assert.Equal(Finding.Note, f.Action);
    }

    [Fact]
    public async Task The_nightly_inspection_reports_once_a_day_and_only_something_new()
    {
        using var db = Test.Db();
        Chat(db, "hey");
        Chat(db, "hey");
        var nightly = new DeweyNightly(db, new DeweyInspector(db), TimeZoneInfo.Utc);
        DateTime night = new(2026, 11, 28, 4, 0, 0, DateTimeKind.Utc);

        Assert.Null(await nightly.RunIfDue(night.AddHours(-2)));   // 2 a.m.: too early
        Message? first = await nightly.RunIfDue(night);
        Assert.NotNull(first);
        Assert.Equal(DeweyNightly.ChatTitle, db.Conversations.Find(first!.ConversationId)!.Title);
        Assert.Equal((first.ConversationId, 1), await nightly.Waiting());   // the button's marker

        Assert.Null(await nightly.RunIfDue(night.AddHours(5)));    // already ran today
        Assert.Null(await nightly.RunIfDue(night.AddDays(1)));     // tomorrow: the same card, nothing new
        Chat(db, "lost", replied: false);
        Assert.NotNull(await nightly.RunIfDue(night.AddDays(2)));  // something new
    }

    [Theory]
    [InlineData("inspect", true)]
    [InlineData("🧹 Inspect", true)]
    [InlineData("can you do an inspection?", true)]
    [InlineData("tidy up her memory", true)]
    [InlineData("please check the chats", true)]
    [InlineData("clean up everything", true)]
    [InlineData("organize A.L.I.C.E.'s facts", true)]
    [InlineData("go through the files", true)]
    [InlineData("I reorganized my closet", false)]   // tidying, but nothing of A.L.I.C.E.'s
    [InlineData("tell me about yourself", false)]
    [InlineData("what's the capital of Japan?", false)]
    public void He_inspects_when_you_ask_him_to(string message, bool inspect) =>
        Assert.Equal(inspect, DeweyInspector.AskedFor(message));

    [Theory]
    [InlineData("hey", 2, "hey (2)")]
    [InlineData("  spaced  ", 1, "spaced (1)")]
    public void Numbered_titles(string title, int n, string expected) =>
        Assert.Equal(expected, DeweyInspector.Numbered(title, n));
}
