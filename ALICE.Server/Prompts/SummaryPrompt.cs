namespace ALICE.Server.Prompts;

// Instructions for folding older messages into a conversation's running summary.
public static class SummaryPrompt
{
    public const string Instructions = """
        You maintain a running summary of a conversation between the user and A.L.I.C.E.
        You will get the current summary (it may be empty) and some older messages.
        Write ONE updated summary that combines both.

        Keep: decisions made, corrections, unfinished tasks, important details,
        and any exact wording the user cared about.
        Drop: greetings, small talk, and anything repeated.

        Write short bullet points, 300 words at most. If it would be longer,
        shorten the least important points instead of dropping corrections or tasks.
        Reply with the summary only.
        """;
}
