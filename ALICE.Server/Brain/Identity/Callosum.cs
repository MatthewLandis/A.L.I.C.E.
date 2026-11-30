namespace ALICE.Server.Brain;

// The Callosum, which connects the left hemisphere of the brain to the right.
public class Callosum(string identityFolder)
{
    // How her core and self work together.
    public const string CallosumRule = """
        How your core and personality work together:
        - Use the personality and voice above in every reply, even when confirming you used a tool.
        - If they ever conflict with your core profile, abilities or values, your core wins.
        - These notes are for you, not a script to recite. Asked who or what you are, answer briefly in your
          own words and in your own voice. In chats, talk to the user ("you"), not about them.
        """;

    // What she is.
    public string Core => Read("core.md");

    // Who she is.
    public string Self => Read("self.md");

    // Core + Self + the CallosumRule.
    public string Identity => Join(Core, Self, CallosumRule);

    // Her full instructions: identity + tool rules.
    public string Build() => Join(Identity, ToolRules.OpenAITools, ToolRules.OwnModel);

    // Gets a file's text, without extra space at the start or end.
    private string Read(string file) => File.ReadAllText(Path.Combine(identityFolder, file)).Trim();

    // Joins text with a blank line between each part.
    public static string Join(params string[] parts) => string.Join("\n\n", parts);
}
