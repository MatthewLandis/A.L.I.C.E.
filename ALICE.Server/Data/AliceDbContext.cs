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

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // One reply has at most one image; the image points at its reply (Images.MessageId).
        // Cascade: deleting a message (or its whole conversation) deletes its image too.
        modelBuilder.Entity<Message>()
            .HasOne(m => m.Image)
            .WithOne(i => i.Message)
            .HasForeignKey<Image>(i => i.MessageId)
            .OnDelete(DeleteBehavior.Cascade);

        // A fact remembers which message it came from. If that message is deleted,
        // keep the fact and just clear the link (SetNull).
        modelBuilder.Entity<Memory>()
            .HasOne(m => m.SourceMessage)
            .WithMany()
            .HasForeignKey(m => m.MessageId)
            .OnDelete(DeleteBehavior.SetNull);

        // Each request Id can only be stored once (Postgres allows many empty/NULL ones).
        modelBuilder.Entity<Message>().HasIndex(m => m.RequestId).IsUnique();
        modelBuilder.Entity<Message>().Property(m => m.RequestId).HasMaxLength(64);
        modelBuilder.Entity<Message>().Property(m => m.CostUsd).HasPrecision(12, 6);
    }
}
