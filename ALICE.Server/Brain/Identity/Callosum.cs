using ALICE.Server.Prompts;

namespace ALICE.Server.Brain;

// ALICE's instructions, built from her brain folder:
//   Brain/core.md  - fixed facts and values; only the user edits it
//   Brain/self.md  - her personality; she rewrites it herself over time (Brain/Identity/SelfModel.cs)
// Order: core.md, then the rules for her tools, then self.md LAST. Models weigh the end of their
// instructions most, and a long block of plain tool rules at the end pulled her into a generic assistant
// voice. So: core = what she is and must do, tools = how to use them, self = how she sounds (always).
// Both files are read again whenever they change (no restart needed). The text stays the same between
// requests otherwise, so OpenAI can keep caching it (cached input is cheaper).
public class AliceInstructions(string brainFolder, ILogger<AliceInstructions> logger)
{
    public const string BrainFolder = "Brain";
    public const string CoreFile = "core.md";
    public const string SelfFile = "self.md";

    // Used if core.md is missing, so she still knows her name.
    public const string FallbackIdentity =
        "You are A.L.I.C.E. (Autonomous Layered Intelligence Coordination Engine), a personal assistant " +
        "built and run by your user. Use read_own_files to look at your own files when asked about yourself.";

    // Put before self.md, so she knows which part is hers and that it applies to every reply.
    public const string SelfHeading =
        "# Who you are now (self.md): your voice\n\n" +
        "Everything above says what you are and what to do; " +
        "this says how you sound. Speak in this voice in EVERY reply: long or short, serious or trivial, " +
        "including confirmations after using a tool. Never fall back to a generic assistant voice. " +
        "Where this conflicts with your core values, the core wins.";

    // How her tools must be used. Not identity: these keep her behaviour correct.
    public static readonly string ToolRules = string.Join("\n\n",
        ReferenceData.Rules,
        MemoryTools.Rules,
        WebSearchTools.Rules,
        ImageTools.Rules,
        ClaudeTools.Rules,
        ConsultTools.Rules,
        SelfFileTools.Rules);

    private readonly Lock gate = new();
    private readonly CachedFile core = new(Path.Combine(brainFolder, CoreFile));
    private readonly CachedFile self = new(Path.Combine(brainFolder, SelfFile));
    private string? text;
    private string identity = "";

    public string SelfPath => self.Path;

    // Everything: core, tool rules, then self last.
    public string Text
    {
        get
        {
            lock (gate)
            {
                bool coreChanged = core.Refresh(logger);
                bool selfChanged = self.Refresh(logger);
                if (text is null || coreChanged || selfChanged)
                {
                    identity = BuildIdentity(core.Text, self.Text);
                    text = Build(core.Text, self.Text);
                    voiceExamples = ParseVoiceExamples(self.Text);
                }
                return text;
            }
        }
    }

    // Just who she is (core + self), without the tool rules. Used by her journal and reflection.
    public string Identity
    {
        get
        {
            lock (gate)
            {
                _ = Text;   // reloads the files if they changed
                return identity;
            }
        }
    }

    // Just core.md (or the fallback). Used by her weekly reflection, which gets self.md separately.
    public string Core
    {
        get
        {
            lock (gate)
            {
                _ = Text;
                return CoreOrFallback(core.Text);
            }
        }
    }

    // The example exchanges from self.md's "## How you sound" section ("User: ..." / "ALICE: ..." lines).
    // ChatPipeline sends them as a short practice conversation before the real one: models copy the tone of
    // their own earlier replies far more than they follow a description of it.
    public IReadOnlyList<VoiceExample> VoiceExamples
    {
        get
        {
            lock (gate)
            {
                _ = Text;
                return voiceExamples;
            }
        }
    }

    private List<VoiceExample> voiceExamples = [];
    public const string ExamplesHeading = "## How you sound";
    public const int MaxVoiceExamples = 6;

    public static List<VoiceExample> ParseVoiceExamples(string? self)
    {
        var examples = new List<VoiceExample>();
        if (string.IsNullOrWhiteSpace(self))
            return examples;
        string[] lines = self.Replace("\r\n", "\n").Split('\n');
        int start = Array.FindIndex(lines, l => l.TrimStart().StartsWith(ExamplesHeading, StringComparison.OrdinalIgnoreCase));
        if (start < 0)
            return examples;

        string? user = null, alice = null;
        void Flush()
        {
            if (!string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(alice) && examples.Count < MaxVoiceExamples)
                examples.Add(new VoiceExample(user.Trim(), alice.Trim()));
            user = alice = null;
        }
        foreach (string line in lines.Skip(start + 1))
        {
            if (line.StartsWith("## "))
                break;   // the next section
            if (line.StartsWith("User:", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                user = line[5..];
            }
            else if (line.StartsWith("ALICE:", StringComparison.OrdinalIgnoreCase) && user is not null)
                alice = line[6..];
            else if (alice is not null)
                alice += "\n" + line;   // a reply can span several lines
            else if (user is not null && line.Trim().Length > 0)
                user += "\n" + line;
        }
        Flush();
        return examples;
    }

    // Who she is, for the journal: core then self (no tool rules).
    public static string BuildIdentity(string? core, string? self) =>
        CoreOrFallback(core) + SelfSection(self);

    // Her instructions for chats: core, tool rules, then self last.
    public static string Build(string? core, string? self) =>
        CoreOrFallback(core) + "\n\n" + ToolRules + SelfSection(self);

    private static string CoreOrFallback(string? core) =>
        string.IsNullOrWhiteSpace(core) ? FallbackIdentity : core.Trim();

    private static string SelfSection(string? self) =>
        string.IsNullOrWhiteSpace(self) ? "" : "\n\n" + SelfHeading + "\n\n" + self.Trim();

    // One file, re-read only when its last-write time changes.
    private sealed class CachedFile(string path)
    {
        public string Path { get; } = path;
        public string? Text { get; private set; }
        private DateTime loadedWriteTime = DateTime.MinValue;
        private bool loaded;

        // Returns true when the text changed (or was read for the first time).
        public bool Refresh(ILogger logger)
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
                logger.LogWarning("Couldn't read {File} ({Reason}).", Path, ex.Message);
                Text = null;
            }
            if (string.IsNullOrWhiteSpace(Text))
                logger.LogWarning("{File} is missing or empty.", Path);
            return true;
        }
    }
}

// One practice exchange from self.md: what the user says, and how ALICE answers in her voice.
public record VoiceExample(string User, string Alice);
