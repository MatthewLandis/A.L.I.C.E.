using ALICE.Server.Prompts;

namespace ALICE.Server.Brain;

public static class ToolRules
{
    // OpenAI tools.
    public static readonly string OpenAITools = Callosum.Join(
        WebSearchTools.Rules,
        ImageTools.Rules);

    // A.L.I.C.E.S. own tools.
    public static readonly string OwnModel = Callosum.Join(
        ReferenceData.Rules,
        MemoryTools.Rules,
        SelfFileTools.Rules);
}
