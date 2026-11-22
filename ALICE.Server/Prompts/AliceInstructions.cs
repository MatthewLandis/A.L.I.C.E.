using ALICE.Server.Prompts.Tools;

namespace ALICE.Server.Prompts;

// ALICE's instructions, built from her brain folder (see Brain/README.md):
//   Brain/core.md  - fixed facts and values; only the user edits it
//   Brain/self.md  - her personality; she rewrites it herself over time (Services/SelfModel.cs)
// followed by the rules for her tools. Both files are read again whenever they change (no restart needed).
// The text stays the same between requests otherwise, so OpenAI can keep caching it (cached input is cheaper).
public class AliceInstructions(string brainFolder, ILogger<AliceInstructions> logger)
{
    public const string BrainFolder = "Brain";
    public const string CoreFile = "core.md";
    public const string SelfFile = "self.md";

    // Used if core.md is missing, so she still knows her name.
    public const string FallbackIdentity =
        "You are A.L.I.C.E. (Autonomous Layered Intelligence Coordination Engine), a personal assistant " +
        "built and run by your user. Use read_own_files to look at your own files when asked about yourself.";

    // Put between core.md and self.md, so she knows which part is hers.
    public const string SelfHeading =
        "# Who you are now (self.md)\n\n" +
        "You wrote this yourself, from what you've learned. It shapes your personality and style; " +
        "where it conflicts with the core above, the core wins.";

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

    // Everything: core, self, tool rules.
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
                    text = identity + "\n\n" + ToolRules;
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

    public static string BuildIdentity(string? core, string? self)
    {
        string result = string.IsNullOrWhiteSpace(core) ? FallbackIdentity : core.Trim();
        if (!string.IsNullOrWhiteSpace(self))
            result += "\n\n" + SelfHeading + "\n\n" + self.Trim();
        return result;
    }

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
