using OpenAI.Responses;

namespace ALICE.Server.Prompts.Tools;

// consult_claude: ALICE asks Claude for a second opinion on her answer before she gives it.
// Runs on our server (Services/ClaudeCritic.cs). It changes nothing, so it's allowed in every chat.
// Only offered when the user turned the second opinion on (Auto or Always).
public static class ConsultTools
{
    public const string Name = "consult_claude";

    public static readonly FunctionTool Definition = ResponseTool.CreateFunctionTool(
        functionName: Name,
        strictModeEnabled: true,
        functionDescription:
            "Ask Claude, your second intelligence, to check your answer before you give it. Claude sees the " +
            "user's facts, the recent conversation, the question, and your draft, and tells you if it agrees, " +
            "would add something, or disagrees. Write your full intended answer as the draft. " +
            "Not for coding tasks (those go to ask_claude). At most once per message.",
        functionParameters: BinaryData.FromString("""
            {
              "type": "object",
              "properties": {
                "question": {
                  "type": "string",
                  "description": "What the user is asking, in full (Claude reads this first)."
                },
                "draft": {
                  "type": "string",
                  "description": "The answer you intend to give, complete."
                },
                "reason": {
                  "type": "string",
                  "description": "Why you want a second opinion, e.g. \"unsure about the numbers\" or \"the user asked what Claude thinks\"."
                }
              },
              "required": ["question", "draft", "reason"],
              "additionalProperties": false
            }
            """));

    // Added to ALICE's instructions (always the same text, so OpenAI's cache keeps working).
    public const string Rules = """
        Second opinion from Claude:
        When the consult_claude tool is available, the user has turned on Claude's second opinion. Claude is your
        second intelligence: you lead and give the final answer; Claude checks it and may catch what you missed.
        - Consult Claude when you're unsure, when the answer really matters (a decision, advice, an important
          factual claim, an analysis or plan), or when the user asks what Claude thinks.
        - Don't consult for small talk, greetings, simple questions, or coding (coding goes to ask_claude).
        - After Claude answers: if it agrees, just give your answer. If it adds or disagrees, weigh it honestly;
          neither of you is automatically right. Check disputed facts with a web search when you can.
          Improve your answer where Claude is right. If you still disagree, say so briefly and why.
        - The user sees Claude's note on its own card under your reply, so don't repeat it word for word.
        """;

    // Added to her instructions when the user chose "Always".
    public const string AlwaysNote = """
        The user set Claude's second opinion to ALWAYS: before you give any answer, call consult_claude with
        your draft, even for simple questions and small talk. The one exception is coding: when the request is
        a coding task for ask_claude, call ask_claude directly and don't consult Claude first.
        """;
}
