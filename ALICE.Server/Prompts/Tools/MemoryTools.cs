using OpenAI.Responses;
using ALICE.Server.Data;

namespace ALICE.Server.Prompts.Tools;

// The tools ALICE can call to manage her long-term memory.
// The server runs them (see Services/MemoryService.cs) against the Memories table.
//
// strictModeEnabled: true makes OpenAI follow each JSON schema exactly, so the server
// always gets the fields it expects. Strict mode needs every property listed in
// "required" and "additionalProperties": false.
public static class MemoryTools
{
    // save_memory: remember a brand-new fact.
    public const string Name = "save_memory";

    public static readonly FunctionTool Definition = ResponseTool.CreateFunctionTool(
        functionName: Name,
        strictModeEnabled: true,
        functionDescription:
            "Save a NEW long-term fact about the user so you remember it in future conversations. " +
            "Use it for lasting things like their name, preferences, projects, or important details. " +
            "Do not save small talk. Before saving, check your memory list: if a fact on the same topic " +
            "already exists (even worded differently), use update_memory to combine or correct it instead.",
        functionParameters: BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "fact": {
                  "type": "string",
                  "description": "One short fact, written about the user. Example: \"User's name is Matt\"."
                }
              },
              "required": ["fact"],
              "additionalProperties": false
            }
            """));

    // update_memory: replace a fact she already has (by its Id) with a corrected one.
    public const string UpdateName = "update_memory";

    public static readonly FunctionTool UpdateDefinition = ResponseTool.CreateFunctionTool(
        functionName: UpdateName,
        strictModeEnabled: true,
        functionDescription:
            "Replace a fact you already remember when the user corrects or changes it, or to combine it " +
            "with new related information. Example: you remember [2] \"User's favorite color is blue\" " +
            "and the user says it is now green: call this with id 2 and the new fact.",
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
              "required": ["id", "fact"],
              "additionalProperties": false
            }
            """));

    // forget_memory: delete a fact (by its Id). With erase = true, also wipe where it came from.
    public const string ForgetName = "forget_memory";

    public static readonly FunctionTool ForgetDefinition = ResponseTool.CreateFunctionTool(
        functionName: ForgetName,
        strictModeEnabled: true,
        functionDescription:
            "Delete a fact you remember when the user asks you to forget it, or when it is no longer true " +
            "and there is nothing to replace it with. If the fact just changed, use update_memory instead. " +
            "Set erase to true ONLY when the user asks to erase, wipe, or completely delete it: then the " +
            "original messages and summaries that mention it are erased too.",
        functionParameters: BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "id": {
                  "type": "integer",
                  "description": "The number in [brackets] in front of the fact to delete."
                },
                "erase": {
                  "type": "boolean",
                  "description": "true = also erase the original messages and summaries. false = just forget the fact."
                }
              },
              "required": ["id", "erase"],
              "additionalProperties": false
            }
            """));

    // Builds the "what you remember" part of the reference data.
    // Each fact shows its Id (so she can update it) and the date she learned it.
    public static string Describe(IEnumerable<Memory> memories)
    {
        var list = memories.ToList();
        if (list.Count == 0)
            return "You do not remember anything about the user yet.";

        return "Things you remember about the user:\n"
            + string.Join("\n", list.Select(m =>
                $"- [{m.Id}] {ReferenceData.Clean(m.Fact)} (saved {m.CreatedAt:MMM d, yyyy})"));
    }
}
