using Microsoft.EntityFrameworkCore;

namespace ALICE.Server.Data;

// The connection between C# and the ALICE_Memory database.
// Each DbSet is one table.
public class AliceDbContext(DbContextOptions<AliceDbContext> options) : DbContext(options)
{
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Memory> Memories => Set<Memory>();
}
