using System.Net;
using System.Text.Json.Nodes;
using ALICE.Server.Brain;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Tests;

// DEWEY, ALICE's organizer: what he reads, which model answers, and what Stop keeps.
public class DeweyChatTests
{
    // Pretends to be Ollama: records the request and streams back a fixed reply.
    private class FakeOllama(string reply) : HttpMessageHandler
    {
        public JsonNode? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancel));
            string lines =
                new JsonObject { ["message"] = new JsonObject { ["content"] = reply } }.ToJsonString() + "\n" +
                new JsonObject { ["done"] = true, ["prompt_eval_count"] = 120, ["eval_count"] = 9 }.ToJsonString() + "\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(lines) };
        }
    }

    private static (DeweyChat dewey, FakeOllama ollama) Make(AliceDbContext db, string reply, string? persona = null)
    {
        var ollama = new FakeOllama(reply);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".md");
        File.WriteAllText(path, persona ?? "You are DEWEY. Clutter offends you.");
        var chat = new OllamaChat(new HttpClient(ollama), new OllamaSettings { Model = "alice:stage2", ContextTokens = 28_672 });
        return (new DeweyChat(db, chat, new DeweySettings(), path), ollama);
    }

    [Fact]
    public async Task He_uses_his_own_model_with_his_personality_and_alices_facts()
    {
        using var db = Test.Db();
        db.Memories.Add(new Memory { Fact = "User's dog is named Biscuit" });
        var chat = new Conversation { Title = "Tidy", Agent = Conversation.Dewey };
        db.Conversations.Add(chat);
        await db.SaveChangesAsync();
        db.Messages.Add(new Message { ConversationId = chat.Id, Role = "user", Text = "How messy is her memory?" });
        await db.SaveChangesAsync();

        var (dewey, ollama) = Make(db, "<think>\n\n</think>\n\nSpotless. Suspiciously spotless.");
        DeweyReply reply = await dewey.Answer(chat.Id, null, CancellationToken.None);

        Assert.Equal("Spotless. Suspiciously spotless.", reply.Text);   // think markers hidden, like hers
        Assert.Equal("dewey:v1", ollama.Body!["model"]!.GetValue<string>());   // not ALICE's model
        Assert.Equal(8_192, ollama.Body["options"]!["num_ctx"]!.GetValue<int>());
        Assert.Equal(150, ollama.Body["options"]!["num_predict"]!.GetValue<int>());   // loop guards
        Assert.Equal(1.15, ollama.Body["options"]!["repeat_penalty"]!.GetValue<double>());
        Assert.Null(ollama.Body["tools"]);   // no tools: he can't change anything yet

        var messages = ollama.Body["messages"]!.AsArray();
        string system = messages[0]!["content"]!.GetValue<string>();
        Assert.StartsWith("You are DEWEY. Clutter offends you.", system);
        Assert.Contains("can't change them", system);
        string facts = messages[1]!["content"]!.GetValue<string>();
        Assert.Contains("<reference_data>", facts);
        Assert.Contains("ALICE's saved facts", facts);
        Assert.Contains("Biscuit", facts);
        Assert.Equal("How messy is her memory?", messages[2]!["content"]!.GetValue<string>());
        Assert.Equal((120, 9), (reply.InputTokens, reply.OutputTokens));
    }

    [Fact]
    public async Task His_examples_are_a_practice_conversation_not_part_of_his_instructions()
    {
        using var db = Test.Db();
        var chat = new Conversation { Agent = Conversation.Dewey };
        db.Conversations.Add(chat);
        await db.SaveChangesAsync();
        db.Messages.Add(new Message { ConversationId = chat.Id, Role = "user", Text = "say something" });
        await db.SaveChangesAsync();

        var (dewey, ollama) = Make(db, "CHAOS.", """
            You are DEWEY. Only order matters.

            ## How you sound
            User: hi
            DEWEY: Is everything in its place?

            User: tell me a fun fact
            DEWEY: A sorted list is a happy list.
            """);
        await dewey.Answer(chat.Id, null, CancellationToken.None);

        var sent = ollama.Body!["messages"]!.AsArray()
            .Select(m => (m!["role"]!.GetValue<string>(), m["content"]!.GetValue<string>())).ToList();
        Assert.DoesNotContain("How you sound", sent[0].Item2);   // instructions: the personality only
        Assert.StartsWith("You are DEWEY. Only order matters.", sent[0].Item2);
        Assert.Contains("<reference_data>", sent[1].Item2);   // the facts, then the examples
        Assert.Equal(("user", ChatPipeline.VoiceExamplesNote), sent[2]);
        Assert.Equal(
            [("user", "hi"), ("assistant", "Is everything in its place?"),
             ("user", "tell me a fun fact"), ("assistant", "A sorted list is a happy list."),
             ("user", "say something")],
            sent.Skip(3).ToList());
    }

    [Fact]
    public async Task An_afterthought_after_two_empty_lines_is_cut()
    {
        using var db = Test.Db();
        var chat = new Conversation { Agent = Conversation.Dewey };
        db.Conversations.Add(chat);
        await db.SaveChangesAsync();

        var (dewey, _) = Make(db, "<think>\n\n</think>\n\nFour, neatly filed!\n</think>\n\nI will remember this.");
        var streamed = new System.Text.StringBuilder();
        DeweyReply reply = await dewey.Answer(chat.Id, t => { streamed.Append(t); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Equal("Four, neatly filed!", reply.Text);
        Assert.DoesNotContain("remember", streamed.ToString());   // never shown, not even briefly
    }

    [Theory]
    [InlineData("Paris. Filed under P.", "Paris. Filed under P.")]
    [InlineData("One.\n\nTwo paragraphs are fine.", "One.\n\nTwo paragraphs are fine.")]
    [InlineData("Done!\n\n\nOkay.", "Done!")]
    [InlineData("Nothing delights me more.\n think", "Nothing delights me more.")]
    [InlineData("I think so.", "I think so.")]   // the real word stays
    public void Only_text_after_two_empty_lines_is_cut(string text, string kept) =>
        Assert.Equal(kept, DeweyChat.CutAfterthought(text));

    [Fact]
    public async Task A_temporary_chat_uses_the_chat_the_browser_sends_and_saves_nothing()
    {
        using var db = Test.Db();
        var (dewey, ollama) = Make(db, "Splendid!");

        DeweyReply reply = await dewey.AnswerTemporary(
            [(true, "hi"), (false, "Salutations!"), (true, "say something")], null, CancellationToken.None);

        Assert.Equal("Splendid!", reply.Text);
        var sent = ollama.Body!["messages"]!.AsArray().Skip(2)
            .Select(m => (m!["role"]!.GetValue<string>(), m["content"]!.GetValue<string>())).ToList();
        Assert.Equal([("user", "hi"), ("assistant", "Salutations!"), ("user", "say something")], sent);
        Assert.Empty(db.Messages);
    }

    [Fact]
    public async Task He_only_reads_his_own_chat()
    {
        using var db = Test.Db();
        var his = new Conversation { Title = "His", Agent = Conversation.Dewey };
        var hers = new Conversation { Title = "Hers" };
        db.Conversations.AddRange(his, hers);
        await db.SaveChangesAsync();
        db.Messages.AddRange(
            new Message { ConversationId = hers.Id, Role = "user", Text = "a secret for ALICE" },
            new Message { ConversationId = his.Id, Role = "user", Text = "Hello DEWEY" },
            new Message { ConversationId = his.Id, Role = Conversation.Dewey, Text = "AT LAST. A VISITOR." },
            new Message { ConversationId = his.Id, Role = "user", Text = "Calm down" });
        await db.SaveChangesAsync();

        var (dewey, ollama) = Make(db, "Never.");
        await dewey.Answer(his.Id, null, CancellationToken.None);

        var sent = ollama.Body!["messages"]!.AsArray().Skip(2)
            .Select(m => (m!["role"]!.GetValue<string>(), m["content"]!.GetValue<string>())).ToList();
        Assert.Equal([("user", "Hello DEWEY"), ("assistant", "AT LAST. A VISITOR."), ("user", "Calm down")], sent);
    }

    [Fact]
    public async Task Stop_keeps_nothing_but_the_stopped_mark_when_nothing_was_said()
    {
        using var db = Test.Db();
        var chat = new Conversation { Agent = Conversation.Dewey };
        db.Conversations.Add(chat);
        await db.SaveChangesAsync();

        var (dewey, _) = Make(db, "unused");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        DeweyReply reply = await dewey.Answer(chat.Id, null, cancelled.Token);

        Assert.True(reply.Stopped);
        Assert.Equal(DeweyChat.StoppedMark, reply.Text);
    }
}

// Who a new chat is with.
public class ConversationAgentTests
{
    [Theory]
    [InlineData(null, "alice")]
    [InlineData("alice", "alice")]
    [InlineData("dewey", "dewey")]
    [InlineData("claude", "claude")]
    [InlineData("someone-else", "alice")]   // unknown: ALICE
    public void A_new_chat_is_with_who_you_picked(string? requested, string agent) =>
        Assert.Equal(agent, Conversation.AgentFrom(requested));
}
