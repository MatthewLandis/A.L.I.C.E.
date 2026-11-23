using ALICE.Server.Services;

namespace ALICE.Server.Tests;

// The tool trace under each reply: one line per tool, and nothing personal in it.
public class ToolTraceTests
{
    [Fact]
    public void File_reads_and_listings_show_the_path()
    {
        var read = ToolTrace.Describe("read_own_files", Test.Args("""{"action":"read","path":"ALICE.Server\\Brain\\Identity\\self.md","start_line":1}"""));
        Assert.Equal(("read_file", "Read file", "ALICE.Server/Brain/Identity/self.md"), (read.Tool, read.Label, read.Detail));

        var list = ToolTrace.Describe("read_own_files", Test.Args("""{"action":"list","path":"","start_line":1}"""));
        Assert.Equal(("list_folder", "Listed folder", "(project folder)"), (list.Tool, list.Label, list.Detail));
    }

    [Theory]
    [InlineData("save_memory", """{"fact":"User's bank PIN is 1234"}""")]
    [InlineData("update_memory", """{"id":3,"fact":"User's bank PIN is 1234"}""")]
    [InlineData("search_history", """{"query":"bank PIN"}""")]
    [InlineData("erase_history", """{"text":"bank PIN 1234"}""")]
    [InlineData("consult_claude", """{"question":"bank PIN?","draft":"1234","reason":"r"}""")]
    [InlineData("ask_claude", """{"task":"store the PIN 1234","new_session":true,"plan_first":false}""")]
    public void Never_repeats_facts_search_words_or_tasks(string tool, string arguments)
    {
        var use = ToolTrace.Describe(tool, Test.Args(arguments));
        Assert.DoesNotContain("1234", use.Detail ?? "");
        Assert.DoesNotContain("PIN", (use.Label + use.Detail));
    }

    [Fact]
    public void Memory_changes_name_the_fact_by_id_only()
    {
        Assert.Equal("fact [3]", ToolTrace.Describe("update_memory", Test.Args("""{"id":3,"fact":"x"}""")).Detail);
        Assert.Equal("fact [7]", ToolTrace.Describe("forget_memory", Test.Args("""{"id":7,"erase":true}""")).Detail);
    }

    [Fact]
    public void A_second_opinion_shows_Claudes_verdict()
    {
        var use = ToolTrace.WithVerdict(ToolTrace.Describe("consult_claude", Test.Args("{}")), "disagree");
        Assert.Equal(("Second opinion", "Claude: disagree"), (use.Label, use.Detail));
    }

    [Fact]
    public void Unknown_tools_and_bad_arguments_still_get_a_line() =>
        Assert.Equal("new_tool", ToolTrace.Describe("new_tool", Test.Args("not json")).Label);
}
