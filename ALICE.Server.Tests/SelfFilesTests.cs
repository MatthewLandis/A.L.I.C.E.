using Microsoft.Extensions.Logging.Abstractions;
using ALICE.Server.Prompts;
using ALICE.Server.Services;

namespace ALICE.Server.Tests;

// read_own_files: ALICE may look at her own project, but never outside it, never at secrets,
// the user's attachments, or build output.
public class SelfFilesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "alice-self-" + Guid.NewGuid().ToString("N"));
    private readonly SelfFiles files;

    public SelfFilesTests()
    {
        Write("ALICE.Server/Identity/ALICE.md", "# A.L.I.C.E.\nYou are ALICE.");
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
        string text = files.Read("ALICE.Server/Identity/ALICE.md");
        Assert.Contains("You are ALICE.", text);
        Assert.StartsWith("<file path=\"ALICE.Server/Identity/ALICE.md\"", text);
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

// Identity/ALICE.md becomes the start of her instructions; her tool rules always follow it.
public class AliceInstructionsTests
{
    [Fact]
    public void Uses_the_identity_file_then_the_tool_rules()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "You are ALICE, and you like rocks.");
            string text = new AliceInstructions(file, NullLogger<AliceInstructions>.Instance).Text;

            Assert.StartsWith("You are ALICE, and you like rocks.", text);
            Assert.EndsWith(AliceInstructions.ToolRules, text);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Picks_up_edits_without_a_restart()
    {
        string file = Path.GetTempFileName();
        try
        {
            var instructions = new AliceInstructions(file, NullLogger<AliceInstructions>.Instance);
            File.WriteAllText(file, "Version one.");
            Assert.StartsWith("Version one.", instructions.Text);

            File.WriteAllText(file, "Version two.");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));   // a clearly newer write
            Assert.StartsWith("Version two.", instructions.Text);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Falls_back_to_a_minimal_identity_when_the_file_is_missing()
    {
        string text = new AliceInstructions(Path.Combine(Path.GetTempPath(), "no-such-alice.md"), NullLogger<AliceInstructions>.Instance).Text;
        Assert.StartsWith(AliceInstructions.FallbackIdentity, text);
    }

    [Fact]
    public void The_real_identity_file_tells_her_to_read_her_files()
    {
        string repo = FindRepo();
        string identity = File.ReadAllText(Path.Combine(repo, "ALICE.Server", AliceInstructions.IdentityPath));
        Assert.Contains("read_own_files", identity);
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
