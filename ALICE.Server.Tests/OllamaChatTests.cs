using ALICE.Server.Brain;
using ALICE.Server.Services;
using OpenAI.Responses;

namespace ALICE.Server.Tests;

// Talking to her own model through Ollama: what she reads, and what is shown of what she writes.
public class OllamaChatTests
{
    [Theory]
    [InlineData("<think>\n\n</think>\n\nBiscuit.", "Biscuit.")]
    [InlineData("Biscuit.", "Biscuit.")]
    [InlineData("<think>\n\n</thi", "")]   // still arriving: show nothing yet
    [InlineData("<thi", "")]
    [InlineData("<b>bold</b>", "<b>bold</b>")]   // other tags are just text
    [InlineData("think\n\n</think>\n\nI'm asking.", "I'm asking.")]   // the block with its "<" missing
    [InlineData("I<think> you're the one who built me.", "I think you're the one who built me.")]
    [InlineData("What do you<think>?", "What do you think?")]
    [InlineData("Fine.</think> Really.", "Fine. Really.")]
    [InlineData("I<thi", "I")]   // maybe a marker still arriving: hold it back
    [InlineData("think twice", "think twice")]   // the real word stays
    public void Think_markers_are_never_shown(string text, string shown) =>
        Assert.Equal(shown, OllamaChat.VisibleText(text));

    [Theory]
    [InlineData("a < b", "a < b")]
    [InlineData("Ends with <", "Ends with <")]   // the finished reply holds nothing back
    [InlineData("I<think> so.", "I think so.")]
    public void The_finished_reply_keeps_everything_else(string text, string shown) =>
        Assert.Equal(shown, OllamaChat.VisibleText(text, final: true));

    [Theory]
    [InlineData("<think>\n\n</think>\n\nHi there, how can I help?", "Hi there, how can I help?")]
    [InlineData("I<think> you gave me a name. What do you<think>?", "I think you gave me a name. What do you think?")]
    [InlineData("think\n\n</think>\n\nThink again.", "Think again.")]
    public void Shown_text_only_grows_as_pieces_arrive(string full, string shown)
    {
        string before = "";
        for (int i = 1; i <= full.Length; i++)
        {
            string now = OllamaChat.VisibleText(full[..i]);
            Assert.StartsWith(before, now);   // never takes back what was already streamed
            before = now;
        }
        Assert.Equal(shown, before);
        Assert.Equal(shown, OllamaChat.VisibleText(full, final: true));
    }

    [Fact]
    public void The_conversation_keeps_roles_and_text()
    {
        var messages = OllamaChat.FromResponseItems(
        [
            ResponseItem.CreateUserMessageItem("<reference_data>\nfacts\n</reference_data>"),
            ResponseItem.CreateUserMessageItem("Hi"),
            ResponseItem.CreateAssistantMessageItem("Hello!"),
        ]);
        Assert.Equal(["user", "user", "assistant"], messages.Select(m => m["role"]!.GetValue<string>()));
        Assert.Equal("Hello!", messages[2]["content"]!.GetValue<string>());
    }

    [Fact]
    public void Pictures_become_a_note_she_can_read()
    {
        var item = ResponseItem.CreateUserMessageItem(
        [
            ResponseContentPart.CreateInputTextPart("What's in this?"),
            ResponseContentPart.CreateInputImagePart(BinaryData.FromBytes([1, 2, 3], "image/png"), null),
        ]);
        string content = OllamaChat.FromResponseItems([item])[0]["content"]!.GetValue<string>();
        Assert.StartsWith("What's in this?", content);
        Assert.Contains("can't see images", content);
    }

    [Fact]
    public void Tools_keep_their_name_and_schema()
    {
        var tool = OllamaChat.Tool(MemoryTools.Definition);
        Assert.Equal("save_memory", tool["function"]!["name"]!.GetValue<string>());
        Assert.Equal("string", tool["function"]!["parameters"]!["properties"]!["fact"]!["type"]!.GetValue<string>());
    }
}
