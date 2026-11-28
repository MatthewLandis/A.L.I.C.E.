using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Tests;

public class AnswerAgainTests
{
    // A chat: you → ALICE → memory note → you → ALICE, plus a fact that came from the first reply.
    private static async Task<(AliceDbContext Db, Conversation Chat, List<Message> Messages)> Chat()
    {
        var db = Test.Db();
        var chat = new Conversation { Title = "Rocks" };
        db.Conversations.Add(chat);
        await db.SaveChangesAsync();
        var messages = new List<Message>
        {
            new() { ConversationId = chat.Id, Role = "user", Text = "I like rocks" },
            new() { ConversationId = chat.Id, Role = "alice", Text = "Noted!" },
            new() { ConversationId = chat.Id, Role = "memory", Text = "[memory] Saved memory: User likes rocks." },
            new() { ConversationId = chat.Id, Role = "user", Text = "Which rock is best?" },
            new() { ConversationId = chat.Id, Role = "alice", Text = "Granite." },
        };
        foreach (var m in messages) { db.Messages.Add(m); await db.SaveChangesAsync(); } // ids in order
        db.Memories.Add(new Memory { Fact = "User likes rocks.", MessageId = messages[1].Id });
        await db.SaveChangesAsync();
        return (db, chat, messages);
    }

    [Fact]
    public async Task Edit_changes_your_message_and_removes_everything_after_it()
    {
        var (db, chat, m) = await Chat();

        Message again = await AnswerAgain.Prepare(db, chat, m[0].Id, "I like shiny rocks", "req-2");

        Assert.Equal("I like shiny rocks", again.Text);
        Assert.Equal("req-2", again.RequestId);
        Assert.Equal([m[0].Id], await db.Messages.Select(x => x.Id).ToListAsync());
        Assert.Single(db.Memories);   // facts are kept
    }

    [Fact]
    public async Task Regenerate_keeps_the_text_and_earlier_messages()
    {
        var (db, chat, m) = await Chat();

        await AnswerAgain.Prepare(db, chat, m[3].Id, "Which rock is best?", "req-3");

        Assert.Equal(["I like rocks", "Noted!", "[memory] Saved memory: User likes rocks.", "Which rock is best?"],
            await db.Messages.OrderBy(x => x.Id).Select(x => x.Text).ToListAsync());
    }

    [Fact]
    public async Task Refuses_replies_old_messages_other_chats_and_empty_text()
    {
        var (db, chat, m) = await Chat();

        await Assert.ThrowsAsync<AnswerAgainException>(() => AnswerAgain.Prepare(db, chat, m[1].Id, "x", null));     // ALICE's reply
        await Assert.ThrowsAsync<AnswerAgainException>(() => AnswerAgain.Prepare(db, chat, 9999, "x", null));        // not in this chat
        await Assert.ThrowsAsync<AnswerAgainException>(() => AnswerAgain.Prepare(db, chat, m[3].Id, "  ", null));    // empty

        chat.SummarizedUpToId = m[1].Id;   // the first two messages are folded into the summary
        var tooOld = await Assert.ThrowsAsync<AnswerAgainException>(() => AnswerAgain.Prepare(db, chat, m[0].Id, "x", null));
        Assert.Contains("summary", tooOld.Message);
        Assert.Equal(5, await db.Messages.CountAsync());   // nothing was removed
    }
}
