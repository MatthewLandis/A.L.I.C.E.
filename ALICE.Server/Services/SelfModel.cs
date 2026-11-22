using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Services;

// The only way Brain/self.md (ALICE's self-written personality) gets changed by code.
// Every change is saved as a SelfVersion with who made it and why, then written to the file,
// which AliceInstructions picks up on her next message. Hand edits to the file are kept too:
// Sync() records them as a version before anything else changes it.
public class SelfModel(AliceDbContext db, string selfPath, ILogger<SelfModel> logger)
{
    // A personality, not a novel: it's sent with every message, so it costs tokens every time.
    public const int MaxChars = 6_000;
    public const int MaxReasonChars = 1_000;

    // One writer at a time across the whole server (the file and the newest version must match).
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public string? Current() => File.Exists(selfPath) ? File.ReadAllText(selfPath) : null;

    // If self.md differs from the newest saved version (first run, or edited by hand), save it as a version.
    // Returns the new version, or null if nothing changed.
    public async Task<SelfVersion?> Sync()
    {
        await Gate.WaitAsync();
        try { return await SyncLocked(); }
        finally { Gate.Release(); }
    }

    // Change self.md. Returns null when done, or the reason it was refused.
    // source: "alice" (her reflection), "rollback", or "hand" (from the API).
    public async Task<string?> Update(string text, string reason, string source)
    {
        text = (text ?? "").Trim();
        reason = (reason ?? "").Trim();
        if (text.Length == 0)
            return "self.md can't be empty.";
        if (text.Length > MaxChars)
            return $"self.md can be at most {MaxChars:N0} characters (this is {text.Length:N0}).";
        if (reason.Length == 0)
            return "Every change needs a reason.";
        if (reason.Length > MaxReasonChars)
            reason = reason[..MaxReasonChars];

        await Gate.WaitAsync();
        try
        {
            await SyncLocked();   // keep any hand edit before replacing it
            if (Normalize(Current()) == Normalize(text))
                return "That's what self.md already says.";

            db.SelfVersions.Add(new SelfVersion { Text = text, Reason = reason, Source = source });
            await db.SaveChangesAsync();
            WriteFile(text);
            logger.LogInformation("self.md changed ({Source}): {Reason}", source, reason);
            return null;
        }
        finally { Gate.Release(); }
    }

    // Put an older version back. It becomes a new version, so the rollback itself can be undone too.
    public async Task<string?> Rollback(int versionId)
    {
        SelfVersion? old = await db.SelfVersions.FindAsync(versionId);
        if (old is null)
            return $"There is no version {versionId}.";
        return await Update(old.Text, $"Rolled back to version {versionId} ({old.CreatedAt:yyyy-MM-dd}).", "rollback");
    }

    public async Task<List<SelfVersion>> History()
    {
        await Sync();
        return await db.SelfVersions.OrderByDescending(v => v.Id).ToListAsync();
    }

    private async Task<SelfVersion?> SyncLocked()
    {
        string? text = Current();
        if (string.IsNullOrWhiteSpace(text))
            return null;
        string? newest = await db.SelfVersions.OrderByDescending(v => v.Id).Select(v => v.Text).FirstOrDefaultAsync();
        if (newest is not null && Normalize(newest) == Normalize(text))
            return null;

        bool first = newest is null;
        var version = new SelfVersion
        {
            Text = text.Trim(),
            Reason = first ? "The starting personality." : "Edited by hand.",
            Source = first ? "seed" : "hand",
        };
        db.SelfVersions.Add(version);
        await db.SaveChangesAsync();
        logger.LogInformation("Saved self.md as version {Id} ({Source}).", version.Id, version.Source);
        return version;
    }

    // Write to a temporary file first, then swap it in, so a crash never leaves self.md half-written.
    private void WriteFile(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(selfPath)!);
        string temp = selfPath + ".tmp";
        File.WriteAllText(temp, text + "\n");
        File.Move(temp, selfPath, overwrite: true);
    }

    // Line endings and surrounding space don't count as a change.
    private static string Normalize(string? text) => (text ?? "").Replace("\r\n", "\n").Trim();
}
