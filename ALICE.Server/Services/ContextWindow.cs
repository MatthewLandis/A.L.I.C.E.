using ALICE.Server.Data;

namespace ALICE.Server.Services;

// Decides how much of a chat ALICE reads word for word, and how much is folded into the summary.
// Pure logic (no database, no OpenAI), so it's easy to test.
public static class ContextWindow
{
    // When to fold: any one of these is enough.
    public const int FoldAt = 30;                  // more than 30 unsummarized messages
    public const int MaxRecentChars = 40_000;      // or more than ~10,000 tokens of text (safety net for a huge paste)
    public const int MaxContextTokens = 24_000;    // or the previous request's REAL input was over 24,000 tokens

    // How much to keep after a fold.
    public const int KeepRecent = 20;              // at most 20 messages
    public const int KeepRecentChars = 16_000;     // within ~4,000 tokens of text

    // lastContextTokens = the real input token count OpenAI reported for the previous reply
    // (Message.ContextTokens), or null if unknown.
    // Returns how many of the OLDEST messages to fold into the summary (0 = none).
    public static int HowManyToFold(IReadOnlyList<Message> recent, int? lastContextTokens)
    {
        int totalChars = recent.Sum(m => m.Text.Length);
        bool tooMany = recent.Count > FoldAt;
        bool tooLong = totalChars > MaxRecentChars;
        bool tooManyTokens = lastContextTokens > MaxContextTokens;
        if (!tooMany && !tooLong && !tooManyTokens)
            return 0;

        // Walk back from the newest message, keeping messages until either limit is reached.
        // The newest message (yours) is always kept, however big it is.
        int keep = 0, keptChars = 0;
        for (int i = recent.Count - 1; i >= 0 && keep < KeepRecent; i--)
        {
            int length = recent[i].Text.Length;
            if (keep > 0 && keptChars + length > KeepRecentChars)
                break;
            keep++;
            keptChars += length;
        }

        // Don't split a question from its answer: the fold must end on one of ALICE's replies.
        int fold = recent.Count - keep;
        while (fold > 0 && recent[fold - 1].Role != "alice")
            fold--;
        return fold;
    }
}
