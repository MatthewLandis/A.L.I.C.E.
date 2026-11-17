using OpenAI.Responses;
using ALICE.Server.Data;

namespace ALICE.Server.Prompts;

// The tools ALICE can call to manage her long-term memory.
// The server runs them against the Memories table.
public static class MemoryTools
{
    // save_memory: remember a brand-new fact.
    public const string Name = "save_memory";

    public static readonly FunctionTool Definition = ResponseTool.CreateFunctionTool(
        functionName: Name,
        strictModeEnabled: false,
        functionDescription:
            "Save a NEW long-term fact about the user so you remember it in future conversations. " +
            "Use it for lasting things like their name, preferences, projects, or important details. " +
            "Do not save small talk. If you already remember something on the same topic, use update_memory instead.",
        functionParameters: BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "fact": {
                  "type": "string",
                  "description": "One short fact, written about the user. Example: \"User's name is Matt\"."
                }
              },
              "required": ["fact"]
            }
            """));

    // update_memory: replace a fact she already has (by its Id) with a corrected one.
    public const string UpdateName = "update_memory";

    public static readonly FunctionTool UpdateDefinition = ResponseTool.CreateFunctionTool(
        functionName: UpdateName,
        strictModeEnabled: false,
        functionDescription:
            "Replace a fact you already remember when the user corrects or changes it. " +
            "Example: you remember [2] \"User's favorite color is blue\" and the user says it is now green: " +
            "call this with id 2 and the new fact.",
        functionParameters: BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "id": {
                  "type": "integer",
                  "description": "The number in [brackets] in front of the fact to replace."
                },
                "fact": {
                  "type": "string",
                  "description": "The corrected fact, written about the user."
                }
              },
              "required": ["id", "fact"]
            }
            """));

    // forget_memory: delete a fact (by its Id) that is wrong, outdated, or the user wants gone.
    public const string ForgetName = "forget_memory";

    public static readonly FunctionTool ForgetDefinition = ResponseTool.CreateFunctionTool(
        functionName: ForgetName,
        strictModeEnabled: false,
        functionDescription:
            "Delete a fact you remember when the user asks you to forget it, or when it is no longer true " +
            "and there is nothing to replace it with. If the fact just changed, use update_memory instead.",
        functionParameters: BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "id": {
                  "type": "integer",
                  "description": "The number in [brackets] in front of the fact to delete."
                }
              },
              "required": ["id"]
            }
            """));

    // Builds the part of ALICE's instructions that lists what she remembers.
    // Each fact shows its Id, e.g. "- [2] User's favorite color is blue", so she can update it.
    public static string Describe(IEnumerable<Memory> memories)
    {
        var list = memories.ToList();
        if (list.Count == 0)
            return "You do not remember anything about the user yet.";

        return "Things you remember about the user from earlier conversations:\n"
            + string.Join("\n", list.Select(m => $"- [{m.Id}] {m.Fact}"));
    }
}
