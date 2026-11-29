namespace ALICE.Server.Data;

// One disagreement between ALICE and the user (or Claude), and how it ended.
// Found by her daily journal (Brain/Journal/DailyJournal.cs); her weekly reflection looks for patterns
// in these, so she learns the right lesson from being wrong instead of guessing.
// Becomes the "Disagreements" table.
public class Disagreement
{
    public int Id { get; set; }

    // The day it happened (the same day as the journal entry that found it).
    public DateOnly Day { get; set; }

    // Who she disagreed with: "user". Older ones can be "claude", from when Claude could check her drafts.
    public string With { get; set; } = "";

    public string Topic { get; set; } = "";
    public string HerPosition { get; set; } = "";
    public string TheirPosition { get; set; } = "";

    // How it ended: one of Outcomes below.
    public string Outcome { get; set; } = "";

    // One sentence: why it ended that way.
    public string Why { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // The possible endings, and what each one teaches her.
    public static readonly IReadOnlyDictionary<string, string> Outcomes = new Dictionary<string, string>
    {
        ["fact_corrected"] = "She was missing or had wrong information, and was corrected. (A lesson about checking facts, not about her opinions.)",
        ["she_changed_mind"] = "She changed her mind because of a real argument or new evidence. (Healthy.)",
        ["she_gave_in"] = "She dropped her position without being given a real reason, just because she was pushed. (The yes-man habit to avoid.)",
        ["they_changed_mind"] = "The user (or Claude) changed their mind; she was right and convinced them.",
        ["still_disagree"] = "They understood each other and still disagree. (Fine: she should keep her view, not quietly drop it.)",
        ["she_ignored"] = "She didn't really respond to the objection at all.",
    };
}
