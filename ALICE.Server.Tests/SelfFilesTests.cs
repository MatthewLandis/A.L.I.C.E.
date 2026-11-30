using Microsoft.Extensions.Logging.Abstractions;
using ALICE.Server.Services;
using ALICE.Server.Brain;
using ALICE.Server.Prompts;

namespace ALICE.Server.Tests;

// read_own_files: ALICE may look at her own project, but never outside it, never at secrets,
// the user's attachments, or build output.
public class SelfFilesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "alice-self-" + Guid.NewGuid().ToString("N"));
    private readonly SelfFiles files;

    public SelfFilesTests()
    {
        Write("ALICE.Server/Brain/Identity/self.md", "# A.L.I.C.E.\nYou are ALICE.");
        Write("ALICE.Server/Services/MemoryService.cs", "class MemoryService {}");
        Write("ALICE.Server/appsettings.json", "{\"OpenAI\":{\"ApiKey\":\"sk-secret\"}}");
        Write("ALICE.Server/appsettings.Development.json", "{}");
        Write(".env", "KEY=secret");
        Write(".git/config", "[core]");
        Write(".alice-uploads/1-shot.png", "png");
        Write("alice.client/node_modules/x/index.js", "x");
        Write("ALICE.Server/bin/Debug/ALICE.Server.dll", "dll");
        Write("ALICE.Server/logo.png", "png");
        files = new SelfFiles(root);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private void Write(string path, string text)
    {
        string full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Fact]
    public void Reads_her_identity_file()
    {
        string text = files.Read("ALICE.Server/Brain/Identity/self.md");
        Assert.Contains("You are ALICE.", text);
        Assert.StartsWith("<file path=\"ALICE.Server/Brain/Identity/self.md\"", text);
    }

    [Fact]
    public void Lists_folders_without_the_off_limits_ones()
    {
        string top = files.List("");
        Assert.Contains("ALICE.Server/", top);
        Assert.Contains("alice.client/", top);
        Assert.DoesNotContain(".git", top);
        Assert.DoesNotContain(".alice-uploads", top);
        Assert.DoesNotContain(".env", top);

        string server = files.List("ALICE.Server");
        Assert.Contains("Services/", server);
        Assert.DoesNotContain("appsettings", server);
        Assert.DoesNotContain("bin/", server);
    }

    [Theory]
    [InlineData("ALICE.Server/appsettings.json")]
    [InlineData("ALICE.Server/appsettings.Development.json")]
    [InlineData(".env")]
    [InlineData(".git/config")]
    [InlineData(".alice-uploads/1-shot.png")]
    [InlineData("alice.client/node_modules/x/index.js")]
    [InlineData("ALICE.Server/bin/Debug/ALICE.Server.dll")]
    [InlineData("ALICE.Server/logo.png")]                     // not a text file
    [InlineData("../outside.txt")]
    [InlineData("ALICE.Server/../../outside.txt")]
    [InlineData("ALICE.Server\\..\\..\\outside.txt")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("/etc/passwd")]
    public void Refuses_what_she_must_not_read(string path)
    {
        string text = files.Read(path);
        Assert.DoesNotContain("<file", text);
        Assert.DoesNotContain("sk-secret", text);
    }

    [Fact]
    public void Cant_list_outside_the_project()
    {
        Assert.Equal("Only files inside your own project folder can be read.", files.List(".."));
        Assert.DoesNotContain("<file", files.List(".git"));
    }

    [Fact]
    public void Long_files_are_cut_off_and_can_be_continued()
    {
        string line = new('x', 999);
        Write("ALICE.Server/Big.cs", string.Join("\n", Enumerable.Repeat(line, 100)));

        string first = files.Read("ALICE.Server/Big.cs");
        Assert.True(first.Length < SelfFiles.MaxChars + 500);
        Assert.Contains("continue with start_line = 41", first);   // 40 lines of 1,000 characters fit

        string next = files.Read("ALICE.Server/Big.cs", 41);
        Assert.Contains("lines 41-80 of 100", next);
    }

    [Fact]
    public void Runs_from_the_tool_call()
    {
        string text = files.Run(Test.Args("""{"action":"read","path":"ALICE.Server/Services/MemoryService.cs","start_line":1}"""));
        Assert.Contains("class MemoryService", text);
    }

    [Fact]
    public void Missing_files_and_folders_say_so()
    {
        Assert.Equal("There is no file \"ALICE.Server/Nope.cs\".", files.Read("ALICE.Server/Nope.cs"));
        Assert.Equal("There is no folder \"Nope\".", files.List("Nope"));
    }
}

// The callosum joins core.md, self.md, the callosum rule and her tool rules (last) into her instructions.
public class CallosumTests : IDisposable
{
    private readonly string brain = Path.Combine(Path.GetTempPath(), "alice-brain-" + Guid.NewGuid().ToString("N"));

    public CallosumTests() => Directory.CreateDirectory(brain);
    public void Dispose() => Directory.Delete(brain, recursive: true);

    private void Write(string file, string text) => File.WriteAllText(Path.Combine(brain, file), text);

    private Callosum Instructions() => new(brain);

    [Fact]
    public void Uses_core_then_self_then_the_callosum_rule_then_the_tool_rules()
    {
        Write("core.md", "You are ALICE. Be honest.");
        Write("self.md", "I like rocks.");

        string Expected(string toolRules) =>
            "You are ALICE. Be honest.\n\nI like rocks.\n\n" + Callosum.CallosumRule + "\n\n" + toolRules;
        Assert.Equal(Expected(ToolRules.OpenAI), Instructions().Build(ToolRules.OpenAI));
        Assert.Equal(Expected(ToolRules.OwnModel), Instructions().Build(ToolRules.OwnModel));
    }

    [Fact]
    public void With_an_empty_self_md_she_still_gets_her_core_callosum_rule_and_tool_rules()
    {
        Write("core.md", "Core only.");
        Write("self.md", "");
        // Extra blank lines are fine here.
        Assert.StartsWith("Core only.", Instructions().Identity);
        Assert.EndsWith(Callosum.CallosumRule, Instructions().Identity);
        Assert.EndsWith(Callosum.CallosumRule + "\n\n" + ToolRules.OpenAI, Instructions().Build(ToolRules.OpenAI));
    }

    [Fact]
    public void The_real_self_md_describes_her_voice()
    {
        string self = File.ReadAllText(Path.Combine(FindRepo(), "ALICE.Server", "Brain", "Identity", "self.md"));
        Assert.Contains("## How you speak", self);
        Assert.True(self.Length <= SelfModel.MaxChars, $"self.md is {self.Length} characters; the limit is {SelfModel.MaxChars}.");
    }

    [Fact]
    public void Identity_is_core_self_and_the_callosum_rule_without_tool_rules()
    {
        Write("core.md", "Core.");
        Write("self.md", "Self.");
        Assert.Equal("Core.\n\nSelf.\n\n" + Callosum.CallosumRule, Instructions().Identity);
    }

    [Fact]
    public void A_locked_file_is_an_error_until_it_is_unlocked()
    {
        Write("core.md", "Core.");
        var instructions = Instructions();

        using (new FileStream(Path.Combine(brain, "core.md"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => instructions.Core);

        Assert.Equal("Core.", instructions.Core);
    }

    [Fact]
    public void A_missing_file_is_an_error_instead_of_leaving_part_of_her_out()
    {
        Write("core.md", "Core.");
        Assert.Throws<FileNotFoundException>(() => Instructions().Build(ToolRules.OwnModel));   // no self.md
        Assert.Throws<FileNotFoundException>(() => Instructions().Self);
    }

    [Fact]
    public void Picks_up_edits_to_either_file_without_a_restart()
    {
        Write("core.md", "Core one.");
        Write("self.md", "Self one.");
        var instructions = Instructions();
        Assert.Contains("Self one.", instructions.Build(ToolRules.OpenAI));

        Write("self.md", "Self two.");
        Assert.Contains("Self two.", instructions.Build(ToolRules.OpenAI));

        Write("core.md", "Core two.");
        Assert.StartsWith("Core two.", instructions.Build(ToolRules.OpenAI));
    }

    [Fact]
    public void With_an_empty_core_md_she_starts_with_her_self()
    {
        Write("core.md", "");
        Write("self.md", "Self.");
        // Extra blank lines are fine here.
        Assert.Equal("Self.\n\n" + Callosum.CallosumRule, Instructions().Identity.Trim());
        Assert.Equal("Self.\n\n" + Callosum.CallosumRule + "\n\n" + ToolRules.OpenAI, Instructions().Build(ToolRules.OpenAI).Trim());
        Assert.Equal("", Instructions().Core);
    }

    [Fact]
    public void The_real_core_keeps_her_honest_and_her_tool_rules_tell_her_to_check_her_files()
    {
        string core = File.ReadAllText(Path.Combine(FindRepo(), "ALICE.Server", "Brain", "Identity", "core.md"));
        Assert.Contains("honesty over approval", core, StringComparison.OrdinalIgnoreCase);
        // How she explains herself lives with the tool, which is part of her instructions on every message.
        Assert.Contains("instead of answering", SelfFileTools.Rules);
        Assert.Contains(SelfFileTools.Rules, ToolRules.OpenAI);
    }

    [Fact]
    public void Voice_examples_come_only_from_their_section()
    {
        string text = """
            ## How you speak
            User: not an example (wrong section)
            ALICE: no

            ## How you sound (examples)

            User: what's 2 + 2?
            ALICE: Four. Even the stones knew that.

            User: I'll start tomorrow.
            ALICE: Tomorrow: the most crowded city in history.
            What's the smallest piece you could do tonight?

            User: a question with no answer

            ## Something else
            User: also not an example
            ALICE: no
            """;

        var examples = VoiceExample.Parse(text);

        Assert.Equal(2, examples.Count);
        Assert.Equal(new VoiceExample("what's 2 + 2?", "Four. Even the stones knew that."), examples[0]);
        Assert.Equal("Tomorrow: the most crowded city in history.\nWhat's the smallest piece you could do tonight?", examples[1].Alice);
    }

    [Fact]
    public void No_examples_section_means_no_examples()
    {
        Assert.Empty(VoiceExample.Parse("Just a personality."));
        Assert.Empty(VoiceExample.Parse(null));
    }

    [Fact]
    public void The_real_self_md_examples_are_picked_up()
    {
        Write("self.md", File.ReadAllText(Path.Combine(FindRepo(), "ALICE.Server", "Brain", "Identity", "self.md")));
        Assert.InRange(VoiceExample.Parse(Instructions().Self).Count, 2, VoiceExample.Max);
    }

    [Fact]
    public void Picks_up_edits_to_her_examples_without_a_restart()
    {
        Write("self.md", "## How you sound\n\nUser: hi\nALICE: One.");
        var instructions = Instructions();
        Assert.Equal("One.", VoiceExample.Parse(instructions.Self).Single().Alice);

        Write("self.md", "## How you sound\n\nUser: hi\nALICE: Two.");
        Assert.Equal("Two.", VoiceExample.Parse(instructions.Self).Single().Alice);
    }

    // Starts from this test file's own folder (the tests may run from a build folder elsewhere).
    private static string FindRepo([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(here)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ALICE.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("ALICE.slnx not found");
    }
}
