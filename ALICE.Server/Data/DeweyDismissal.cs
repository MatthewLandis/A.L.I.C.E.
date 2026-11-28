namespace ALICE.Server.Data;

// A card of D.E.W.E.Y.'s you skipped ("not a problem, don't show again"). His inspection never shows a card
// with this key again. The key describes WHAT was found (e.g. which chats, and their names), so if those
// things change, it counts as a new finding and can show up again.
// Becomes the "DeweyDismissals" table.
public class DeweyDismissal
{
    public int Id { get; set; }
    public string Key { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
