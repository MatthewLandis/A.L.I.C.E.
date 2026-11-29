using ALICE.Server.Prompts;

namespace ALICE.Server.Brain;

public class Callosum(string identityFolder)
{
    // Runs after core.md and self.md are read.
    public const string CallosumRule =
        "Speak in the voice below (self.md) in every reply, even confirmations after using a tool. " +
        "Where it conflicts with your core values, the core wins.";

    // How her tools must be used. When to use a toll. When not to. How to treat the resuts.
    public static readonly string ToolRules = Join(
        ReferenceData.Rules,
        MemoryTools.Rules,
        WebSearchTools.Rules,
        ImageTools.Rules,
        ClaudeTools.Rules,
        ConsultTools.Rules,
        SelfFileTools.Rules);

    // The same for her OWN model, whose web search and images work differently, and without Claude.
    // Telling her about tools she doesn't have invites her to pretend she used them.
    public static readonly string OwnModelToolRules = Join(
        ReferenceData.Rules,
        MemoryTools.Rules,
        PaidTools.Rules,
        SelfFileTools.Rules);

    // Everything built from the two files, rebuilt together whenever either one changes.
    private sealed record Snapshot(string Text, string OwnText, string Identity, string Core, IReadOnlyList<VoiceExample> VoiceExamples);
    private readonly CachedFile core = new(Path.Combine(identityFolder, "core.md"));
    private readonly CachedFile self = new(Path.Combine(identityFolder, "self.md"));
    private Snapshot? snapshot;
    private readonly Lock gate = new();

    public string SelfPath => self.Path;

    // For chats: core, tool rules, then self last.
    public string Text => Current.Text;

    // For chats with her own model.
    public string OwnModelText => Current.OwnText;

    // Just who she is (core + self), without the tool rules. Used by her daily journal.
    public string Identity => Current.Identity;

    // Just core.md. Used by her weekly reflection, which gets self.md separately to edit it.
    public string Core => Current.Core;

    // The practice exchanges from self.md (see VoiceExample.cs), sent before each chat.
    public IReadOnlyList<VoiceExample> VoiceExamples => Current.VoiceExamples;

    // The latest snapshot: checks both files' "last saved" times and rebuilds everything if either changed.
    private Snapshot Current
    {
        get
        {
            lock (gate)
            {
                bool coreChanged = core.Refresh();
                bool selfChanged = self.Refresh();
                if (snapshot is null || coreChanged || selfChanged)
                    snapshot = new Snapshot(
                        Build(core.Text, self.Text),
                        Build(core.Text, self.Text, OwnModelToolRules),
                        BuildIdentity(core.Text, self.Text),
                        Clean(core.Text),
                        VoiceExample.Parse(self.Text));
                return snapshot;
            }
        }
    }

    // Who she is, for the journal: core then self (no tool rules).
    public static string BuildIdentity(string? core, string? self) =>
        Join(Clean(core), SelfSection(self));

    // Her instructions for chats: core, tool rules, then self last.
    // A missing file is just left out.
    // toolRules: null = ToolRules.
    public static string Build(string? core, string? self, string? toolRules = null) =>
        Join(Clean(core), toolRules ?? ToolRules, SelfSection(self));

    private static string Clean(string? text) => (text ?? "").Trim();

    private static string SelfSection(string? self) =>
        string.IsNullOrWhiteSpace(self) ? "" : CallosumRule + "\n\n" + self.Trim();

    // The parts that aren't empty, with a blank line between each.
    private static string Join(params string[] parts) =>
        string.Join("\n\n", parts.Where(p => p.Length > 0));

    // One file, re-read only when its last-write time changes.
    private sealed class CachedFile(string path)
    {
        public string Path { get; } = path;
        public string? Text { get; private set; }
        private DateTime loadedWriteTime = DateTime.MinValue;
        private bool loaded;

        // Returns true when the text changed (or was read for the first time).
        // A file that's missing or can't be read counts as empty.
        public bool Refresh()
        {
            DateTime written = File.Exists(Path) ? File.GetLastWriteTimeUtc(Path) : DateTime.MinValue;
            if (loaded && written == loadedWriteTime)
                return false;
            loaded = true;
            loadedWriteTime = written;
            try
            {
                Text = File.Exists(Path) ? File.ReadAllText(Path) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Text = null;
            }
            return true;
        }
    }
}
