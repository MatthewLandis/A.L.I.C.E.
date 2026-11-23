namespace ALICE.Server.Data;

// One version of Brain/Identity/self.md, ALICE's self-written personality. Every change is kept,
// with who made it and why, so you can see how she has grown and roll back any change.
// Becomes the "SelfVersions" table. See Brain/Identity/SelfModel.cs.
public class SelfVersion
{
    public int Id { get; set; }
    public string Text { get; set; } = "";

    // Why it changed, e.g. "Seed", "Edited by hand", or ALICE's own reason after a reflection.
    public string Reason { get; set; } = "";

    // Who changed it: "seed", "hand" (you edited the file), "alice" (her reflection), "rollback".
    public string Source { get; set; } = "";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
