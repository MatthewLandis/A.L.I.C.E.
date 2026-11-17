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
    }
}
