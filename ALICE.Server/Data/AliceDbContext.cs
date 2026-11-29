using Microsoft.EntityFrameworkCore;

namespace ALICE.Server.Data;

// The connection between C# and the ALICE_Memory database.
// Each DbSet is one table.
public class AliceDbContext(DbContextOptions<AliceDbContext> options) : DbContext(options)
{
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Memory> Memories => Set<Memory>();
    public DbSet<Image> Images => Set<Image>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<JournalEntry> JournalEntries => Set<JournalEntry>();
    public DbSet<SelfVersion> SelfVersions => Set<SelfVersion>();
    public DbSet<Disagreement> Disagreements => Set<Disagreement>();
    public DbSet<Reflection> Reflections => Set<Reflection>();
    public DbSet<VoiceMark> VoiceMarks => Set<VoiceMark>();
    public DbSet<DeweyDismissal> DeweyDismissals => Set<DeweyDismissal>();
    public DbSet<PaidToolUse> PaidToolUses => Set<PaidToolUse>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // One reply has at most one image; the image points at its reply (Images.MessageId).
        // Cascade: deleting a message (or its whole conversation) deletes its image too.
        modelBuilder.Entity<Message>()
            .HasOne(m => m.Image)
            .WithOne(i => i.Message)
            .HasForeignKey<Image>(i => i.MessageId)
            .OnDelete(DeleteBehavior.Cascade);

        // Your attachments belong to your message; deleting the message (or chat) deletes them.
        modelBuilder.Entity<Attachment>()
            .HasOne(a => a.Message)
            .WithMany(m => m.Attachments)
            .HasForeignKey(a => a.MessageId)
            .OnDelete(DeleteBehavior.Cascade);

        // A fact remembers which message it came from. If that message is deleted,
        // keep the fact and just clear the link (SetNull).
        modelBuilder.Entity<Memory>()
            .HasOne(m => m.SourceMessage)
            .WithMany()
            .HasForeignKey(m => m.MessageId)
            .OnDelete(DeleteBehavior.SetNull);

        // D.E.W.E.Y.'s dismissed cards: each one once.
        modelBuilder.Entity<DeweyDismissal>().HasIndex(d => d.Key).IsUnique();

        // Paid tools: counted per tool and month.
        modelBuilder.Entity<PaidToolUse>().HasIndex(u => new { u.Tool, u.UsedAt });
        modelBuilder.Entity<PaidToolUse>().Property(u => u.Tool).HasMaxLength(32);
        modelBuilder.Entity<PaidToolUse>().Property(u => u.CostUsd).HasPrecision(12, 6);

        // Your 👍 / ✏️ on a reply: one per reply, deleted with it (Edit / Regenerate, deleting the chat).
        modelBuilder.Entity<VoiceMark>()
            .HasOne(v => v.Message)
            .WithOne(m => m.VoiceMark)
            .HasForeignKey<VoiceMark>(v => v.MessageId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<VoiceMark>().Property(v => v.Kind).HasMaxLength(16);
        modelBuilder.Entity<Message>().Property(m => m.Model).HasMaxLength(100);

        // Each request Id can only be stored once (Postgres allows many empty/NULL ones).
        modelBuilder.Entity<Message>().HasIndex(m => m.RequestId).IsUnique();
        modelBuilder.Entity<Message>().Property(m => m.RequestId).HasMaxLength(64);
        modelBuilder.Entity<Message>().Property(m => m.CostUsd).HasPrecision(12, 6);
        modelBuilder.Entity<Message>().Property(m => m.AgentLog).HasColumnType("jsonb");

        // One journal entry per day.
        modelBuilder.Entity<JournalEntry>().HasIndex(j => j.Day).IsUnique();
        modelBuilder.Entity<Disagreement>().HasIndex(d => d.Day);
        // One reflection per week.
        modelBuilder.Entity<Reflection>().HasIndex(r => r.WeekEnd).IsUnique();

        if (Database.IsNpgsql())
        {
            // Meaning search (pgvector): a vector(1536) column, plus an HNSW index that finds the
            // closest meanings quickly, measured by "cosine distance" (0 = same meaning, 2 = opposite).
            modelBuilder.HasPostgresExtension("vector");
            modelBuilder.Entity<Message>().Property(m => m.Embedding).HasColumnType($"vector({EmbeddingSize})");
            modelBuilder.Entity<Message>().HasIndex(m => m.Embedding).HasMethod("hnsw").HasOperators("vector_cosine_ops");
        }
        else
        {
            // The in-memory database used by the tests doesn't understand vectors.
            modelBuilder.Entity<Message>().Ignore(m => m.Embedding);
        }
    }

    // text-embedding-3-small returns 1,536 numbers per text.
    public const int EmbeddingSize = 1536;
}
