namespace ALICE.Server.Data;

// One weekly reflection: after each week (Monday to Sunday) ALICE reads that week's journal entries and
// disagreements, writes down what she learned, and decides whether to change her personality (Brain/Identity/self.md).
// See Brain/Reflection/WeeklyReflection.cs. Becomes the "Reflections" table.
public class Reflection
{
    public int Id { get; set; }

    // The week this is about (local days). At most one reflection per week.
    public DateOnly WeekStart { get; set; }
    public DateOnly WeekEnd { get; set; }

    // Her reflection notes (Markdown), in her own words.
    public string Text { get; set; } = "";

    // Did self.md change? If so, SelfVersionId is the new version and Reason is why she changed it.
    // If she wanted a change that was refused (e.g. too drastic), Changed is false and Reason says why.
    public bool Changed { get; set; }
    public string Reason { get; set; } = "";
    public int? SelfVersionId { get; set; }

    // How many journal entries she read.
    public int EntryCount { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
