namespace ALICE.Server.Data;

// One day in ALICE's journal: what she noticed about that day's conversations, written by her
// after the day is over (see Brain/Journal/DailyJournal.cs). Becomes the "JournalEntries" table.
// These are the raw material for her weekly reflection later on.
public class JournalEntry
{
    public int Id { get; set; }

    // The day this entry is about, in the server's local time. At most one entry per day.
    public DateOnly Day { get; set; }

    public string Text { get; set; } = "";

    // How many of your messages she read to write it (0 days are skipped, so this is at least 1).
    public int MessageCount { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
