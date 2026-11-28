using System.Text.RegularExpressions;
using ALICE.Server.Services;

namespace ALICE.Server.Brain;

// D.E.W.E.Y.'s disk report (phase 2): old model versions that nothing uses anymore, with their size and the
// command to remove them. READ-ONLY: he never deletes anything. You run the command; "Done, check it" on the
// card only checks they're gone (DeweyFixes → CheckRemoved).
//
// Never suggested (the keep rules):
// - the models A.L.I.C.E. and D.E.W.E.Y. use (Ollama:Model, Dewey:Model), under any of their names;
// - their training versions (e.g. alice:stage2 is the same model as alice:stage2-v6, so "stage2-v6" is kept);
// - everything that isn't a numbered stage-2 version: the Qwen base, stage 1 (what D.E.W.E.Y. is trained from),
//   and the small training results in outputs/stage2-v* (any version can be rebuilt from those);
// - anything in Dewey:Keep: a version ("stage2-v4") or an Ollama name ("alice:stage2-v4").
public partial class DeweyDiskCheck(OllamaChat ollama, OllamaSettings ollamaSettings, DeweySettings dewey, string trainingFolder)
{
    public async Task<List<Finding>> Inspect()
    {
        var findings = new List<Finding>();
        List<OllamaModel> models;
        try
        {
            models = await ollama.ListModels();
        }
        catch (Exception)
        {
            return findings;   // Ollama isn't running: no disk report this time (the folders need its answer too)
        }

        var inUse = new[] { ollamaSettings.Model, dewey.Model }.Select(FullName).ToHashSet();
        var usedDigests = models.Where(m => inUse.Contains(m.Name)).Select(m => m.Digest).ToHashSet();
        // The versions in use: every name of a model in use, e.g. "alice:stage2-v6" → "stage2-v6".
        var keptVersions = models.Where(m => usedDigests.Contains(m.Digest)).Select(m => Version(m.Name))
            .Concat(dewey.Keep.Select(k => Version(k)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Kept(string versionOrName) =>
            keptVersions.Contains(Version(versionOrName)) || dewey.Keep.Contains(versionOrName, StringComparer.OrdinalIgnoreCase);

        // 1. Ollama models nothing uses. A model with several names is only freed when all of them go,
        //    so if one of its names is kept, all of them are.
        var keptDigests = models.Where(m => Kept(m.Name)).Select(m => m.Digest).ToHashSet();
        var unused = models.Where(m => !usedDigests.Contains(m.Digest) && !keptDigests.Contains(m.Digest)).ToList();
        if (unused.Count > 0)
        {
            long size = unused.GroupBy(m => m.Digest).Sum(g => g.First().Size);
            findings.Add(new Finding("", Finding.UnusedModels, Finding.CheckRemoved,
                $"{unused.Count} Ollama model{(unused.Count == 1 ? "" : "s")} nothing uses ({Gb(size)})",
                "Old versions that neither A.L.I.C.E. nor D.E.W.E.Y. runs. Remove them, then click Done.",
                unused.Select(m => new FindingItem(0, m.Name, null, Gb(m.Size))).ToList(),
                Command: string.Join("\n", unused.Select(m => $"ollama rm {m.Name}"))));
        }

        // 2. Old training files: the full-size copy of each stage-2 version (models/alice-stage2-vN) and the
        //    converted files given to Ollama (outputs/gguf), for versions that aren't kept.
        var files = new List<(string Path, long Size, bool Folder)>();
        foreach (string folder in Folders(Path.Combine(trainingFolder, "models")))
        {
            Match m = StageVersion().Match(Path.GetFileName(folder));
            if (m.Success && !Kept(m.Groups[1].Value))
                files.Add((folder, FolderSize(folder), true));
        }
        foreach (string file in Files(Path.Combine(trainingFolder, "outputs", "gguf"), "*.gguf"))
        {
            string name = Path.GetFileName(file);
            Match m = StageVersion().Match(name);
            // The bf16 files are only a step on the way to the small ones Ollama uses: never needed again.
            bool intermediate = name.EndsWith("-bf16.gguf", StringComparison.OrdinalIgnoreCase);
            if (intermediate || (m.Success && !Kept(m.Groups[1].Value)))
                files.Add((file, new FileInfo(file).Length, false));
        }
        if (files.Count > 0)
        {
            long size = files.Sum(f => f.Size);
            findings.Add(new Finding("", Finding.OldTrainingFiles, Finding.CheckRemoved,
                $"{files.Count} old training file{(files.Count == 1 ? "" : "s")} ({Gb(size)})",
                "Full-size copies of old versions. They can be rebuilt from the small results in training/outputs, " +
                "which are kept. Remove them, then click Done.",
                files.Select(f => new FindingItem(0, Relative(f.Path), null, Gb(f.Size))).ToList(),
                Command: string.Join("\n", files.Select(f =>
                    f.Folder ? $"Remove-Item -Recurse -Force \"{f.Path}\"" : $"Remove-Item -Force \"{f.Path}\""))));
        }
        return findings;
    }

    // "Done, check it": which of the card's items are really gone. Throws if none are.
    public async Task<string> CheckRemoved(Finding f)
    {
        var names = f.Kind == Finding.UnusedModels
            ? (await ollama.ListModels()).Select(m => m.Name).ToHashSet()
            : [];
        var still = f.Items.Where(i => f.Kind == Finding.UnusedModels
                ? names.Contains(i.Text)
                : Directory.Exists(FullPath(i.Text)) || File.Exists(FullPath(i.Text)))
            .Select(i => i.Text).ToList();
        int gone = f.Items.Count - still.Count;
        if (gone == 0)
            throw new FindingException("Nothing is removed yet. Run the commands first, then click Done.");
        return $"{gone} of {f.Items.Count} removed." + (still.Count == 0 ? "" : $" Still there: {string.Join(", ", still)}.");
    }

    // "alice:stage2-v6" → "stage2-v6"; "alice-stage2-v6" → "stage2-v6"; "stage2-v6" → itself.
    public static string Version(string name)
    {
        Match m = StageVersion().Match(name);
        if (m.Success)
            return m.Groups[1].Value;
        int colon = name.IndexOf(':');
        return colon >= 0 ? name[(colon + 1)..] : name;
    }

    // "dewey:v1" stays; "dewey" means "dewey:latest" to Ollama.
    private static string FullName(string model) => model.Contains(':') ? model : model + ":latest";

    // 1 GB = 1,000,000,000 bytes, like Windows Explorer's "size on disk" in decimal units (and Ollama).
    public static string Gb(long bytes) => $"{bytes / 1e9:0.0} GB";

    private string Relative(string path) => Path.GetRelativePath(trainingFolder, path).Replace('\\', '/');
    private string FullPath(string relative) => Path.GetFullPath(Path.Combine(trainingFolder, relative));

    private static IEnumerable<string> Folders(string path) => Directory.Exists(path) ? Directory.GetDirectories(path) : [];
    private static IEnumerable<string> Files(string path, string pattern) => Directory.Exists(path) ? Directory.GetFiles(path, pattern) : [];

    private static long FolderSize(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    // A numbered stage-2 version anywhere in a name: "stage2-v6".
    [GeneratedRegex(@"(stage2-v\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex StageVersion();
}
