using System.Net;
using System.Text.Json.Nodes;
using ALICE.Server.Brain;
using ALICE.Server.Services;

namespace ALICE.Server.Tests;

// D.E.W.E.Y.'s disk report: what he suggests removing, what he must always keep, and the Done check.
// Uses a pretend Ollama and a temporary training folder; nothing real is touched.
public class DeweyDiskCheckTests : IDisposable
{
    private readonly string training = Path.Combine(Path.GetTempPath(), "dewey-disk-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(training))   // (tests that don't call Make never create it)
            Directory.Delete(training, recursive: true);
    }

    // Pretends to be Ollama's model list. Models: (name, digest); every model is 5 GB.
    private class FakeOllama(List<(string Name, string Digest)> models) : HttpMessageHandler
    {
        public List<(string Name, string Digest)> Models = models;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var list = new JsonArray(Models.Select(m => (JsonNode)new JsonObject
                { ["name"] = m.Name, ["size"] = 5_000_000_000L, ["digest"] = m.Digest }).ToArray());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(new JsonObject { ["models"] = list }.ToJsonString()) });
        }
    }

    private static readonly List<(string, string)> Models =
    [
        ("alice:stage2", "d6"), ("alice:stage2-v6", "d6"),   // in use, under two names
        ("alice:stage1", "d1"), ("dewey:v1", "d1"),           // in use (D.E.W.E.Y.)
        ("alice:stage2-v4", "d4"), ("alice:stage2-v5", "d5"), // old versions
    ];

    private (DeweyDiskCheck check, FakeOllama ollama) Make(params string[] keep)
    {
        foreach (string folder in (string[])["Qwen3-8B-Base", "alice-stage1", "alice-stage2-v4", "alice-stage2-v5", "alice-stage2-v6"])
        {
            Directory.CreateDirectory(Path.Combine(training, "models", folder));
            File.WriteAllText(Path.Combine(training, "models", folder, "model.safetensors"), "1234");
        }
        Directory.CreateDirectory(Path.Combine(training, "outputs", "gguf"));
        Directory.CreateDirectory(Path.Combine(training, "outputs", "stage2-v4"));   // small results: always kept
        foreach (string file in (string[])["alice-stage1-q4_k_m.gguf", "alice-stage1-bf16.gguf",
                     "alice-stage2-v4-q4_k_m.gguf", "alice-stage2-v6-q4_k_m.gguf"])
            File.WriteAllText(Path.Combine(training, "outputs", "gguf", file), "12");

        var ollama = new FakeOllama([.. Models]);
        var settings = new OllamaSettings { Model = "alice:stage2" };
        var check = new DeweyDiskCheck(new OllamaChat(new HttpClient(ollama), settings), settings,
            new DeweySettings { Model = "dewey:v1", Keep = [.. keep] }, training);
        return (check, ollama);
    }

    [Fact]
    public async Task It_suggests_only_old_versions_and_never_what_is_in_use()
    {
        var (check, _) = Make();
        var findings = await check.Inspect();

        Finding models = Assert.Single(findings, f => f.Kind == Finding.UnusedModels);
        Assert.Equal(["alice:stage2-v4", "alice:stage2-v5"], models.Items.Select(i => i.Text));
        Assert.Equal("ollama rm alice:stage2-v4\nollama rm alice:stage2-v5", models.Command);
        Assert.Contains("10.0 GB", models.Title);

        Finding files = Assert.Single(findings, f => f.Kind == Finding.OldTrainingFiles);
        Assert.Equal(
            ["models/alice-stage2-v4", "models/alice-stage2-v5", "outputs/gguf/alice-stage1-bf16.gguf", "outputs/gguf/alice-stage2-v4-q4_k_m.gguf"],
            files.Items.Select(i => i.Text).Order());
        // Never: the Qwen base, stage 1, the version in use (v6), stage 1's small gguf, the small training results.
        Assert.Contains("Remove-Item -Recurse -Force", files.Command);
        Assert.All(files.Items, i => Assert.DoesNotContain("v6", i.Text));
    }

    [Fact]
    public async Task The_keep_rule_protects_a_version_everywhere()
    {
        var (check, _) = Make("stage2-v4");
        var findings = await check.Inspect();

        Assert.Equal(["alice:stage2-v5"], findings.Single(f => f.Kind == Finding.UnusedModels).Items.Select(i => i.Text));
        Assert.DoesNotContain(findings.Single(f => f.Kind == Finding.OldTrainingFiles).Items, i => i.Text.Contains("v4"));
    }

    [Fact]
    public async Task The_keep_rule_also_takes_an_ollama_name()
    {
        var (check, _) = Make("alice:stage2-v5");
        var findings = await check.Inspect();
        Assert.Equal(["alice:stage2-v4"], findings.Single(f => f.Kind == Finding.UnusedModels).Items.Select(i => i.Text));
    }

    [Fact]
    public async Task Done_checks_what_is_really_gone()
    {
        var (check, ollama) = Make();
        var findings = await check.Inspect();
        Finding models = findings.Single(f => f.Kind == Finding.UnusedModels);

        var ex = await Assert.ThrowsAsync<FindingException>(() => check.CheckRemoved(models));   // nothing run yet
        Assert.Contains("Run the commands first", ex.Message);

        ollama.Models.RemoveAll(m => m.Name == "alice:stage2-v4");   // you ran one of the two commands
        Assert.Equal("1 of 2 removed. Still there: alice:stage2-v5.", await check.CheckRemoved(models));

        Finding files = findings.Single(f => f.Kind == Finding.OldTrainingFiles);
        foreach (FindingItem item in files.Items)
        {
            string path = Path.Combine(training, item.Text);
            if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path);
        }
        Assert.Equal("4 of 4 removed.", await check.CheckRemoved(files));
    }

    [Fact]
    public async Task No_disk_report_when_ollama_is_not_running()
    {
        var settings = new OllamaSettings { Url = "http://127.0.0.1:9" };   // nothing listens there
        var check = new DeweyDiskCheck(new OllamaChat(new HttpClient(), settings), settings, new DeweySettings(), training);
        Assert.Empty(await check.Inspect());
    }

    [Theory]
    [InlineData("alice:stage2-v6", "stage2-v6")]
    [InlineData("alice-stage2-v6", "stage2-v6")]
    [InlineData("alice-stage2-v6-q4_k_m.gguf", "stage2-v6")]
    [InlineData("dewey:v1", "v1")]
    public void Version_names(string name, string version) => Assert.Equal(version, DeweyDiskCheck.Version(name));
}
