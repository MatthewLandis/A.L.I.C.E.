using ALICE.Server.Prompts;

namespace ALICE.Server.Brain;

public static class ToolRules
{
    public static readonly string OpenAI = string.Join("\n\n",
        ReferenceData.Rules,
        MemoryTools.Rules,
        WebSearchTools.Rules,
        ImageTools.Rules,
        ClaudeTools.Rules,
        SelfFileTools.Rules);

    public static readonly string OwnModel = string.Join("\n\n",
        ReferenceData.Rules,
        MemoryTools.Rules,
        PaidTools.Rules,
        SelfFileTools.Rules);
}
