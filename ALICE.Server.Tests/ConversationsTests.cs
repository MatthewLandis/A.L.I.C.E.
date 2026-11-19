using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Controllers;
using ALICE.Server.Data;

namespace ALICE.Server.Tests;

public class ConversationsTests
{
    // Two chats: "Rocks" (older, but used most recently) and "Cooking".
    private static async Task<(AliceDbContext Db, ConversationsController Api, Conversation Rocks, Conversation Cooking)> Setup()
    {
        var db = Test.Db();
        var rocks = new Conversation { Title = "Rocks", CreatedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc) };
        var cooking = new Conversation { Title = "Cooking", CreatedAt = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc) };
        db.Conversations.AddRange(rocks, cooking);
        await db.SaveChangesAsync();
        db.Messages.AddRange(
            new Message { ConversationId = cooking.Id, Role = "user", Text = "How do I boil pasta?", CreatedAt = new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc) },
            new Message { ConversationId = rocks.Id, Role = "user", Text = "My favorite GRANITE is from Vermont.", CreatedAt = new DateTime(2026, 11, 5, 9, 0, 0, DateTimeKind.Utc) },
            new Message { ConversationId = rocks.Id, Role = "memory", Text = "[memory] pasta note", CreatedAt = new DateTime(2026, 11, 5, 9, 1, 0, DateTimeKind.Utc) });
        db.Memories.Add(new Memory { Fact = "User likes granite." });
        await db.SaveChangesAsync();
        return (db, new ConversationsController(db), rocks, cooking);
    }

    [Fact]
    public async Task Lists_the_most_recently_used_chats_first()
    {
        var (_, api, rocks, cooking) = await Setup();
        var list = await api.List();
        Assert.Equal([rocks.Id, cooking.Id], list.Select(c => c.Id));
        Assert.Equal(new DateTime(2026, 11, 5, 9, 1, 0, DateTimeKind.Utc), list[0].UpdatedAt);
    }

    [Fact]
    public async Task Search_finds_titles_and_message_text_in_any_case()
    {
        var (_, api, rocks, cooking) = await Setup();

        var byText = await api.List("granite");
        var hit = Assert.Single(byText);
        Assert.Equal(rocks.Id, hit.Id);
        Assert.Equal("My favorite GRANITE is from Vermont.", hit.Snippet);

        Assert.Equal([cooking.Id], (await api.List("COOK")).Select(c => c.Id));   // title
        Assert.Equal([cooking.Id], (await api.List("pasta")).Select(c => c.Id));  // ALICE's memory notes don't count
        Assert.Empty(await api.List("volcano"));
    }

    [Fact]
    public async Task Rename_trims_and_refuses_empty_names()
    {
        var (db, api, rocks, _) = await Setup();
        Assert.IsType<NoContentResult>(await api.Rename(rocks.Id, new RenameRequest("  Rock collection  ")));
        Assert.Equal("Rock collection", (await db.Conversations.FindAsync(rocks.Id))!.Title);
        Assert.IsType<BadRequestObjectResult>(await api.Rename(rocks.Id, new RenameRequest("   ")));
        Assert.IsType<NotFoundResult>(await api.Rename(999, new RenameRequest("x")));
    }

    [Fact]
    public async Task Delete_removes_the_chat_and_its_messages_but_keeps_facts()
    {
        var (db, api, rocks, cooking) = await Setup();
        Assert.IsType<NoContentResult>(await api.Delete(rocks.Id));
        Assert.Equal([cooking.Id], await db.Conversations.Select(c => c.Id).ToListAsync());
        Assert.All(await db.Messages.ToListAsync(), m => Assert.Equal(cooking.Id, m.ConversationId));
        Assert.Single(db.Memories);
        Assert.IsType<NotFoundResult>(await api.Delete(rocks.Id));
    }

    [Theory]
    [InlineData("short text with rocks", "rocks", "short text with rocks")]
    [InlineData("line one\nline   two", "two", "line one line two")]   // line breaks and extra spaces flattened
    public void Snippet_shows_the_words_in_context(string text, string query, string expected)
    {
        Assert.Equal(expected, ConversationsController.Snippet(text, query));
    }

    [Fact]
    public void Long_snippets_are_cut_with_dots()
    {
        string text = new string('a', 200) + " rocks " + new string('b', 200);
        string snippet = ConversationsController.Snippet(text, "rocks");
        Assert.StartsWith("…", snippet);
        Assert.EndsWith("…", snippet);
        Assert.Contains("rocks", snippet);
        Assert.True(snippet.Length < 110);
    }
}
