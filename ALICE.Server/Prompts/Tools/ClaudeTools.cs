using OpenAI.Responses;

namespace ALICE.Server.Prompts.Tools;

// ask_claude: hands a coding task on the ALICE project to Claude, a coding agent that can read and
// edit ALICE's files and run commands (see alice.agent). Runs on our server, like the memory tools.
// Before Claude starts, the user must approve the task; then every edit and command is approved too.
public static class ClaudeTools
{
    public const string Name = "ask_claude";

    public static readonly FunctionTool Definition = ResponseTool.CreateFunctionTool(
        functionName: Name,
        strictModeEnabled: true,
        functionDescription:
            "Hand a coding task on the A.L.I.C.E. project (this app's own code) to Claude, a coding agent that can " +
            "read the project's files, edit them, and run commands such as builds and tests. Use it when the user asks " +
            "you to write, change, fix, or investigate ALICE's code. Not for general questions or other projects. " +
            "Describe the task completely and specifically (Claude doesn't see this conversation, only its own " +
            "earlier tasks in this chat when you continue them with new_session = false). " +
            "Send one job as ONE call with all its steps, not one call per step: each call is a separate task " +
            "that the user has to approve again. " +
            "The user is asked to approve the task before it starts, and approves every edit and command. " +
            "When it finishes, show the user Claude's report, including any code exactly as Claude wrote it.",
        functionParameters: BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "task": {
                  "type": "string",
                  "description": "The complete task for Claude, e.g. \"In alice.client, add a Clear button to the chat page that empties the message list.\""
                },
                "new_session": {
                  "type": "boolean",
                  "description": "false = continue Claude's previous task in this chat (Claude remembers what it did; use for follow-ups like \"make it less round\"). true = start fresh (an unrelated task)."
                },
                "plan_first": {
                  "type": "boolean",
                  "description": "true = Claude first looks around and shows the user a plan to approve (or ask changes to) before it changes anything. Use it for bigger tasks (several files, a new feature, a redesign) or whenever the user asks to see a plan first. false = small, clear changes."
                }
              },
              "required": ["task", "new_session", "plan_first"],
              "additionalProperties": false
            }
            """));

    // Added to ALICE's instructions.
    public const string Rules = """
        Coding with Claude (ask_claude):
        - Coding on your own project goes to Claude. You don't edit files or run git yourself; Claude does
          (including commits and pushes when the user asks; put that in the task).
        - Give Claude a complete task description: it does not see this conversation. Continue Claude's earlier
          task in this chat (new_session = false) for follow-ups; start fresh (new_session = true) for unrelated work.
        - Use plan_first = true for bigger tasks or when the user wants to see a plan first.
        - For visual tasks, ask Claude to look at the result: it can take screenshots of the running app.
        - Attachments in normal chats are saved at paths shown like ".alice-uploads/12-shot.png". When a coding
          task needs one ("make the page look like this screenshot"), give Claude that path.
        - A note "↩ The user undid Claude's file changes…" at the end of a reply means those changes are gone.
        - Afterwards, show Claude's report faithfully, with its code exactly as written.
        """;
}
