using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Tests;

public class MemoryServiceTests
{
    // ---------- save_memory ----------

    [Fact]
    public async Task Save_stores_the_fact_with_its_source_message()
    {
        using var db = Test.Db();
        var memory = Test.Memory(db);
        memory.SourceMessageId = 42;

        string result = await memory.Save(Test.Args("""{"fact":"User likes rocks."}"""));

        Assert.Equal("Saved.", result);
        Memory saved = Assert.Single(db.Memories);
        Assert.Equal("User likes rocks.", saved.Fact);
        Assert.Equal(42, saved.MessageId);
        Assert.Contains(memory.Notes, n => n.Contains("Saved memory"));
    }

    [Theory]
    [InlineData("user likes rocks")]       // different case, no period
    [InlineData("User  likes   rocks!")]   // extra spaces, "!"
    public async Task Save_refuses_a_duplicate_with_different_case_or_spacing(string again)
    {
        using var db = Test.Db();
        var memory = Test.Memory(db);
        await memory.Save(Test.Args("""{"fact":"User likes rocks."}"""));

        string result = await memory.Save(Test.Args($$"""{"fact":"{{again}}"}"""));

        Assert.StartsWith("Already remembered", result);
        Assert.Single(db.Memories);
    }

    [Fact]
    public async Task Save_refuses_empty_and_too_long_facts()
    {
        using var db = Test.Db();
        var memory = Test.Memory(db);

        Assert.Contains("empty", await memory.Save(Test.Args("""{"fact":"   "}""")));
        Assert.Contains("at most 300", await memory.Save(Test.Args($$"""{"fact":"{{new string('x', 301)}}"}""")));
        Assert.Empty(db.Memories);
    }

    // ---------- update_memory ----------

    [Fact]
    public async Task Update_changes_the_fact()
    {
        using var db = Test.Db();
        db.Memories.Add(new Memory { Id = 1, Fact = "Favorite color is blue." });
        await db.SaveChangesAsync();

        string result = await Test.Memory(db).Update(Test.Args("""{"id":1,"fact":"Favorite color is green."}"""));

        Assert.Equal("Updated.", result);
        Assert.Equal("Favorite color is green.", db.Memories.Single().Fact);
    }

    [Fact]
    public async Task Update_refuses_to_copy_another_fact_or_a_missing_id()
    {
        using var db = Test.Db();
        db.Memories.AddRange(new Memory { Id = 1, Fact = "Likes rocks." }, new Memory { Id = 2, Fact = "Has a dog." });
        await db.SaveChangesAsync();
        var memory = Test.Memory(db);

        Assert.Contains("already remembered as [1]", await memory.Update(Test.Args("""{"id":2,"fact":"likes rocks"}""")));
        Assert.Contains("no memory [99]", await memory.Update(Test.Args("""{"id":99,"fact":"Anything."}""")));
        Assert.Equal("Has a dog.", (await db.Memories.FindAsync(2))!.Fact);
    }

    // ---------- forget_memory ----------

    [Fact]
    public async Task Forget_removes_the_fact_and_the_note_does_not_repeat_it()
    {
        using var db = Test.Db();
        db.Memories.Add(new Memory { Id = 3, Fact = "Favorite color is purple." });
        await db.SaveChangesAsync();
        var memory = Test.Memory(db);

        string result = await memory.Forget(Test.Args("""{"id":3,"erase":false}"""));

        Assert.Equal("Forgotten.", result);
        Assert.Empty(db.Memories);
        string note = Assert.Single(memory.Notes);
        Assert.DoesNotContain("purple", note);
    }

    [Fact]
    public async Task Erase_redacts_only_messages_the_model_changed_and_rewrites_summaries()
    {
        using var db = Test.Db();
        db.Conversations.Add(new Conversation { Id = 1, Title = "chat", Summary = "- Likes pretzels." });
        db.Messages.AddRange(
            new Message { Id = 10, ConversationId = 1, Role = "user", Text = "I love pretzels. Also, hi!", Embedding = new Pgvector.Vector(new float[] { 1, 2 }) },
            new Message { Id = 11, ConversationId = 1, Role = "alice", Text = "Noted: pretzels!" },
            new Message { Id = 12, ConversationId = 1, Role = "user", Text = "The weather is nice." });
        db.Memories.Add(new Memory { Id = 5, Fact = "User loves pretzels.", MessageId = 10 });
        await db.SaveChangesAsync();

        var ai = new FakeAI
        {
            // Pretend the model redacted message 10, left 11 alone, and (wrongly) answered for an unknown id 999.
            RedactAnswer = (_, msgs) =>
            [
                new Redaction(10, "I love [erased]. Also, hi!", true),
                new Redaction(11, "Noted: pretzels!", false),
                new Redaction(999, "should be ignored", true),
            ],
        };
        var history = new FakeHistory { Mentions = [12] };
        var memory = Test.Memory(db, ai, history);
        memory.ConversationId = 1;

        string result = await memory.Forget(Test.Args("""{"id":5,"erase":true}"""));

        Assert.Empty(db.Memories);
        Assert.Equal([10, 11, 12], ai.RedactedIdsAsked.Order());   // source, its reply, and the search hit
        Assert.Equal("I love [erased]. Also, hi!", (await db.Messages.FindAsync(10))!.Text);
        Assert.Null((await db.Messages.FindAsync(10))!.Embedding);   // old meaning cleared, re-embedded later
        Assert.Equal("Noted: pretzels!", (await db.Messages.FindAsync(11))!.Text);   // changed = false → untouched
        Assert.Equal(1, ai.SummaryRewrites);
        Assert.Equal("summary without it", (await db.Conversations.FindAsync(1))!.Summary);
        Assert.Contains("Erased it from 1 of 3", result);
    }

    [Fact]
    public async Task EraseHistory_works_without_a_saved_fact()
    {
        using var db = Test.Db();
        db.Conversations.Add(new Conversation { Id = 1, Title = "chat" });
        db.Messages.Add(new Message { Id = 20, ConversationId = 1, Role = "user", Text = "My locker code is 4321. Nice weather!" });
        await db.SaveChangesAsync();
        var ai = new FakeAI { RedactAnswer = (_, _) => [new Redaction(20, "My locker code is [erased]. Nice weather!", true)] };
        var memory = Test.Memory(db, ai, new FakeHistory { Mentions = [20] });
        memory.ConversationId = 1;

        string result = await memory.EraseHistory(Test.Args("""{"information":"the user's locker code 4321"}"""));

        Assert.StartsWith("Done.", result);
        Assert.Equal("My locker code is [erased]. Nice weather!", (await db.Messages.FindAsync(20))!.Text);
        Assert.DoesNotContain("4321", Assert.Single(memory.Notes));
    }

    // ---------- clean-up ----------

    [Fact]
    public async Task Cleanup_is_skipped_when_no_fact_overlaps()
    {
        using var db = Test.Db();
        db.Memories.Add(new Memory { Id = 1, Fact = "Matthew's dog is named Snoozer." });
        await db.SaveChangesAsync();
        var ai = new FakeAI();
        var memory = Test.Memory(db, ai);

        await memory.Save(Test.Args("""{"fact":"Matthew likes rocks."}"""));
        await memory.RunCleanupIfNeeded();

        Assert.Equal(0, ai.CleanupCalls);   // no OpenAI call spent
    }

    [Fact]
    public async Task Cleanup_merges_overlapping_facts()
    {
        using var db = Test.Db();
        db.Memories.Add(new Memory { Id = 1, Fact = "User likes rocks." });
        await db.SaveChangesAsync();
        var ai = new FakeAI();
        var memory = Test.Memory(db, ai);

        await memory.Save(Test.Args("""{"fact":"User collects rocks."}"""));
        int newId = db.Memories.Max(m => m.Id);
        ai.CleanupAnswer = [new("update", 1, "User likes and collects rocks."), new("forget", newId, "")];
        await memory.RunCleanupIfNeeded();

        Assert.Equal(1, ai.CleanupCalls);
        Assert.Equal("User likes and collects rocks.", Assert.Single(db.Memories).Fact);
        Assert.Contains(memory.Notes, n => n.Contains("merged memory"));
    }

    [Fact]
    public async Task Cleanup_ignores_a_suggestion_that_deletes_without_merging()
    {
        using var db = Test.Db();
        db.Memories.Add(new Memory { Id = 1, Fact = "User likes rocks." });
        await db.SaveChangesAsync();
        var ai = new FakeAI();
        var memory = Test.Memory(db, ai);

        await memory.Save(Test.Args("""{"fact":"User collects rocks."}"""));
        ai.CleanupAnswer = [new("forget", 1, "")];   // delete with no update = not allowed
        await memory.RunCleanupIfNeeded();

        Assert.Equal(2, await db.Memories.CountAsync());
    }

    // ---------- Memory page ----------

    [Fact]
    public async Task User_can_edit_and_delete_facts()
    {
        using var db = Test.Db();
        db.Memories.Add(new Memory { Id = 1, Fact = "Old." });
        await db.SaveChangesAsync();
        var memory = Test.Memory(db);

        Assert.Null(await memory.EditFromUser(1, "New."));
        Assert.Equal("New.", db.Memories.Single().Fact);
        Assert.True(await memory.DeleteFromUser(1));
        Assert.False(await memory.DeleteFromUser(1));
        Assert.Empty(db.Memories);
    }
}
