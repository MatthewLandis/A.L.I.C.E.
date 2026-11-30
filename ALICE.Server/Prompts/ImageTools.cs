namespace ALICE.Server.Prompts;

// Image generation: PaidToolChooser decides when to use it, and our server asks OpenAI.
public static class ImageTools
{
    public const string Name = "create_image";

    // Tells the browser what kind of file her images are.
    public const string ContentType = "image/webp";

    // The second half of ToolRules.OpenAITools, right after WebSearchTools.Rules: the last rule covers web search too.
    public const string Rules = """
        - With a create_image result: just say briefly what was made. If it failed, say so.
        - Without a result after their message, nothing was searched or made: never say or imply it was. Don't guess
          at current facts (today's news, prices, scores, latest versions); say you don't know, and that they can
          ask you to look it up.
        """;
}
