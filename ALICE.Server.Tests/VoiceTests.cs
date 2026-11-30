using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using ALICE.Server.Brain;
using ALICE.Server.Controllers;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Tests;

// 👍 / ✏️ on her replies, and the stage 2 export built from them.
public class VoiceTests
{
    private const string Own = "ollama:alice:stage1";
    private static readonly DateTime Day = new(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);

    // A chat: you, her (own model), you, her (OpenAI), you, her (own model, used a tool).
    private static async Task<(AliceDbContext Db, VoiceController Api)> Setup()
    {
        var db = Test.Db();
        db.Conversations.Add(new Conversation { Id = 1, Title = "chat" });
        db.Messages.AddRange(
            new Message { Id = 1, ConversationId = 1, Role = "user", Text = "Hi!", CreatedAt = Day },
            new Message { Id = 2, ConversationId = 1, Role = "alice", Text = "Hello! How can I help you today?", Model = Own, CreatedAt = Day.AddMinutes(1) },
            new Message { Id = 3, ConversationId = 1, Role = "user", Text = "Tell me a joke.", CreatedAt = Day.AddMinutes(2) },
            new Message { Id = 4, ConversationId = 1, Role = "alice", Text = "Why did the chicken…", Model = "openai:gpt-6.2-astra", CreatedAt = Day.AddMinutes(3) },
            new Message { Id = 5, ConversationId = 1, Role = "user", Text = "Remember my dog is Biscuit.", CreatedAt = Day.AddMinutes(4) },
            new Message { Id = 6, ConversationId = 1, Role = "alice", Text = "Saved!", Model = Own, AgentLog = """[{"type":"tool_use"}]""", CreatedAt = Day.AddMinutes(5) });
        db.Memories.AddRange(
            new Memory { Id = 1, Fact = "User's name is Matt", CreatedAt = Day.AddDays(-1) },
            new Memory { Id = 2, Fact = "User's dog is named Biscuit", CreatedAt = Day.AddMinutes(5) });   // saved later
        await db.SaveChangesAsync();
        return (db, new VoiceController(db, Identity()));
    }

    // core.md and self.md (with one practice exchange) in a fresh folder.
    private static Callosum Identity()
    {
        string folder = Directory.CreateTempSubdirectory("alice-identity-").FullName;
        File.WriteAllText(Path.Combine(folder, "core.md"), "You are A.L.I.C.E.");
        File.WriteAllText(Path.Combine(folder, "self.md"),
            "You are dry.\n\n" + ChatPipeline.ExamplesHeading + "\n\nUser: what's 2+2?\nALICE: Four. Obviously.\n");
        return new Callosum(folder);
    }

    [Fact]
    public async Task The_prompt_is_what_her_own_model_gets_with_core_and_self()
    {
        var (_, api) = await Setup();
        VoicePrompt prompt = api.Prompt();
        Assert.StartsWith("You are A.L.I.C.E.", prompt.System);
        Assert.Contains("Four. Obviously.", prompt.System);   // self.md, with its examples
        Assert.EndsWith(Callosum.CallosumRule + "\n\n" + ToolRules.OpenAITools + "\n\n" + ToolRules.OwnModel, prompt.System);
        Assert.Equal(ChatPipeline.VoiceExamplesNote, prompt.ExamplesNote);
        Assert.Equal([new VoicePromptExample("what's 2+2?", "Four. Obviously.")], prompt.Examples);
    }

    [Fact]
    public async Task Approving_is_only_for_her_own_models_replies()
    {
        var (db, api) = await Setup();
        Assert.IsType<NoContentResult>(await api.Mark(2, new VoiceMarkRequest("approved")));
        var refused = Assert.IsType<BadRequestObjectResult>(await api.Mark(4, new VoiceMarkRequest("approved")));
        Assert.Contains("another AI", (string)refused.Value!);
        // ...but you may rewrite another AI's reply: the rewrite is your writing.
        Assert.IsType<NoContentResult>(await api.Mark(4, new VoiceMarkRequest("rewritten", "  Why did the chicken cross the road?  ")));
        Assert.Equal("Why did the chicken cross the road?", db.VoiceMarks.Single(v => v.MessageId == 4).Text);
        Assert.Equal([VoiceMark.Approved, VoiceMark.Rewritten], db.VoiceMarks.OrderBy(v => v.MessageId).Select(v => v.Kind));
    }

    [Fact]
    public async Task Replies_that_used_tools_your_messages_and_empty_rewrites_are_refused()
    {
        var (_, api) = await Setup();
        Assert.IsType<BadRequestObjectResult>(await api.Mark(6, new VoiceMarkRequest("approved")));
        Assert.IsType<BadRequestObjectResult>(await api.Mark(1, new VoiceMarkRequest("rewritten", "x")));
        Assert.IsType<BadRequestObjectResult>(await api.Mark(2, new VoiceMarkRequest("rewritten", "   ")));
        Assert.IsType<BadRequestObjectResult>(await api.Mark(2, new VoiceMarkRequest("loved")));
        Assert.IsType<NotFoundResult>(await api.Mark(99, new VoiceMarkRequest("approved")));
    }

    [Fact]
    public async Task A_new_mark_replaces_the_old_one_and_unmark_removes_it()
    {
        var (db, api) = await Setup();
        await api.Mark(2, new VoiceMarkRequest("approved"));
        await api.Mark(2, new VoiceMarkRequest("rewritten", "Hey you."));
        var mark = Assert.Single(db.VoiceMarks);
        Assert.Equal(("rewritten", "Hey you."), (mark.Kind, mark.Text));
        await api.Unmark(2);
        Assert.Empty(db.VoiceMarks);
    }

    [Fact]
    public async Task Export_builds_the_conversation_she_saw_with_your_rewrites()
    {
        var (db, _) = await Setup();
        db.VoiceMarks.AddRange(
            new VoiceMark { MessageId = 2, Kind = VoiceMark.Rewritten, Text = "Hey Matt! What's up?" },
            new VoiceMark { MessageId = 4, Kind = VoiceMark.Rewritten, Text = "Okay: why did the scarecrow win an award?" });
        await db.SaveChangesAsync();

        var examples = await new VoiceTraining(db).Export();

        Assert.Equal(2, examples.Count);
        var second = examples[1]["messages"]!.AsArray().Select(m => (m!["role"]!.GetValue<string>(), m["content"]!.GetValue<string>())).ToList();
        Assert.Equal("system", second[0].Item1);
        Assert.Contains("User's name is Matt", second[1].Item2);          // facts she had then...
        Assert.DoesNotContain("Biscuit", second[1].Item2);                // ...not ones saved later
        Assert.Equal(("assistant", "Hey Matt! What's up?"), second[3]);   // her earlier reply: your rewrite
        Assert.Equal(("user", "Tell me a joke."), second[4]);
        Assert.Equal(("assistant", "Okay: why did the scarecrow win an award?"), second[^1]);
        Assert.Equal(6, examples[1]["tools"]!.AsArray().Count);
    }

    [Fact]
    public async Task Export_skips_stopped_replies()
    {
        var (db, _) = await Setup();
        (await db.Messages.FindAsync(2))!.Text = "Hello! How can*(stopped)*";
        db.VoiceMarks.Add(new VoiceMark { MessageId = 2, Kind = VoiceMark.Approved });
        await db.SaveChangesAsync();
        Assert.Empty(await new VoiceTraining(db).Export());
    }

    [Fact]
    public async Task Erasing_a_fact_also_erases_it_from_your_rewrites()
    {
        var (db, _) = await Setup();
        db.VoiceMarks.Add(new VoiceMark { Id = 7, MessageId = 2, Kind = VoiceMark.Rewritten, Text = "Hi! How's Biscuit?" });
        await db.SaveChangesAsync();
        var ai = new FakeAI
        {
            RedactAnswer = (_, msgs) => msgs.Select(m => m.Text.Contains("Biscuit")
                ? new Redaction(m.Id, m.Text.Replace("Biscuit", "[erased]"), true)
                : new Redaction(m.Id, m.Text, false)).ToList(),
        };
        var memory = Test.Memory(db, ai, new FakeHistory { Mentions = [5] });
        memory.ConversationId = 1;

        string result = await memory.Forget(Test.Args("""{"id":2,"erase":true}"""));

        Assert.Equal("Hi! How's [erased]?", db.VoiceMarks.Single().Text);
        Assert.Contains("1 of the user's rewrites", result);
    }
}
