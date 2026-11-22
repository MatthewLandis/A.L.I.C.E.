using ALICE.Server.Prompts.Tools;

namespace ALICE.Server.Prompts;

// ALICE's instructions: her identity and personality from Identity/ALICE.md, followed by the rules
// for her tools. ALICE.md is a plain file so it can be edited without touching code; it's read again
// whenever it changes (no restart needed). The text stays the same between requests otherwise,
// so OpenAI can keep caching it (cached input tokens are cheaper).
public class AliceInstructions(string identityFile, ILogger<AliceInstructions> logger)
{
    public const string IdentityPath = "Identity/ALICE.md";

    // Used if ALICE.md is missing, so she still knows her name.
    public const string FallbackIdentity =
        "You are A.L.I.C.E. (Autonomous Layered Intelligence Coordination Engine), a personal assistant " +
        "built and run by your user. Use read_own_files to look at your own files when asked about yourself.";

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
    private DateTime loadedWriteTime;
    private string? text;
    private string identity = "";

    public string Text
    {
        get
        {
            lock (gate)
            {
                DateTime written = File.Exists(identityFile) ? File.GetLastWriteTimeUtc(identityFile) : DateTime.MinValue;
                if (text is null || written != loadedWriteTime)
                {
                    identity = ReadIdentity();
                    text = Build(identity);
                    loadedWriteTime = written;
                }
                return text;
            }
        }
    }

    // Just who she is (ALICE.md), without the tool rules. Used by her journal.
    public string Identity
    {
        get
        {
            lock (gate)
            {
                _ = Text;   // reloads ALICE.md if it changed
                return identity;
            }
        }
    }

    public static string Build(string identity) => identity.Trim() + "\n\n" + ToolRules;

    private string ReadIdentity()
    {
        try
        {
            string identity = File.ReadAllText(identityFile);
            if (!string.IsNullOrWhiteSpace(identity))
                return identity;
            logger.LogWarning("{File} is empty; ALICE is using a minimal identity.", identityFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Couldn't read {File} ({Reason}); ALICE is using a minimal identity.", identityFile, ex.Message);
        }
        return FallbackIdentity;
    }
}
