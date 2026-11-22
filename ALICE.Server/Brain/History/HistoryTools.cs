using OpenAI.Responses;

namespace ALICE.Server.Brain;

// search_history: lets ALICE look through ALL past conversations, not just the current one.
// The server runs it with PostgreSQL full-text search (see Brain/History/HistoryService.cs).
public static class HistoryTools
{
    public const string SearchName = "search_history";

    public static readonly FunctionTool SearchDefinition = ResponseTool.CreateFunctionTool(
        functionName: SearchName,
        strictModeEnabled: true,
        functionDescription:
            "Search all past conversations with the user (including older parts of this one that you only " +
            "see as a summary). Use it when the user refers to something discussed before that is not in your " +
            "saved facts or the recent messages, e.g. \"that Angular bug we fixed\" or \"what did I say about X\". " +
            "It matches both exact words and meaning, so describe what you're looking for in a few words " +
            "(e.g. \"login problem on the website\"). If nothing is found, try different words once, then say you could not find it.",
        functionParameters: BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "query": {
                  "type": "string",
                  "description": "What to look for, in a few words, e.g. \"angular proxy error\"."
                }
              },
              "required": ["query"],
              "additionalProperties": false
            }
            """));

    // erase_history: wipe something the user said from stored messages and summaries,
    // even if it was never saved as a fact. (Runs in Brain/Memory/MemoryService.cs.)
    public const string EraseName = "erase_history";

    public static readonly FunctionTool EraseDefinition = ResponseTool.CreateFunctionTool(
        functionName: EraseName,
        strictModeEnabled: true,
        functionDescription:
            "Erase a piece of information from all stored messages and conversation summaries, when the user " +
            "asks you to erase, wipe, or delete something they said (e.g. a code, an address, a private detail). " +
            "Only the words that reveal it are replaced with [erased]. If the information is ALSO in your saved " +
            "facts, use forget_memory with erase = true instead (that removes the fact and erases the history).",
        functionParameters: BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "information": {
                  "type": "string",
                  "description": "What to erase, described clearly, e.g. \"the user's locker code 4321\"."
                }
              },
              "required": ["information"],
              "additionalProperties": false
            }
            """));
}
