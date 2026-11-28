using Microsoft.Extensions.Logging.Abstractions;
using ALICE.Server.Data;
using ALICE.Server.Services;
using ALICE.Server.Brain;

namespace ALICE.Server.Tests;

// Brain/Identity/self.md: every change is kept as a version, hand edits are never lost, and any change can be rolled back.
public class SelfModelTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "alice-self-model-" + Guid.NewGuid().ToString("N"));
    private string SelfPath => Path.Combine(folder, "self.md");

    public SelfModelTests() => Directory.CreateDirectory(folder);
    public void Dispose() => Directory.Delete(folder, recursive: true);

    private SelfModel Self(AliceDbContext db) => new(db, SelfPath, NullLogger<SelfModel>.Instance);

    [Fact]
    public async Task Sync_saves_the_starting_file_once_as_the_seed()
    {
        using var db = Test.Db();
        File.WriteAllText(SelfPath, "I am dry and curious.\r\n");
        var self = Self(db);

        SelfVersion? seed = await self.Sync();
        Assert.NotNull(seed);
        Assert.Equal("seed", seed.Source);
        Assert.Equal("I am dry and curious.", seed.Text);

        Assert.Null(await self.Sync());   // nothing changed
        Assert.Single(db.SelfVersions);
    }

    [Fact]
    public async Task Sync_keeps_a_hand_edit_as_its_own_version()
    {
        using var db = Test.Db();
        File.WriteAllText(SelfPath, "One.");
        var self = Self(db);
        await self.Sync();

        File.WriteAllText(SelfPath, "Two, edited by hand.");
        SelfVersion? edit = await self.Sync();

        Assert.Equal("hand", edit?.Source);
        Assert.Equal(2, db.SelfVersions.Count());
    }

    [Fact]
    public async Task Update_writes_the_file_and_records_who_and_why()
    {
        using var db = Test.Db();
        File.WriteAllText(SelfPath, "One.");
        var self = Self(db);

        var (problem, version) = await self.Update("Shorter answers.", "Long answers got skimmed all week.", "alice");
        Assert.Null(problem);
        Assert.Equal("alice", version!.Source);

        Assert.Equal("Shorter answers.", File.ReadAllText(SelfPath).Trim());
        var versions = db.SelfVersions.OrderBy(v => v.Id).ToList();
        Assert.Equal(["seed", "alice"], versions.Select(v => v.Source));
        Assert.Equal("Long answers got skimmed all week.", versions[1].Reason);
    }

    [Fact]
    public async Task Update_saves_a_hand_edit_before_replacing_it()
    {
        using var db = Test.Db();
        File.WriteAllText(SelfPath, "One.");
        var self = Self(db);
        await self.Sync();
        File.WriteAllText(SelfPath, "My hand edit.");

        await self.Update("Hers.", "Reflection.", "alice");

        Assert.Contains(db.SelfVersions, v => v.Text == "My hand edit." && v.Source == "hand");
    }

    [Fact]
    public async Task Update_refuses_bad_changes()
    {
        using var db = Test.Db();
        File.WriteAllText(SelfPath, "Same.");
        var self = Self(db);

        Assert.Contains("empty", (await self.Update("  ", "why", "alice")).Problem);
        Assert.Contains("reason", (await self.Update("New.", " ", "alice")).Problem);
        Assert.Contains("at most", (await self.Update(new string('x', SelfModel.MaxChars + 1), "why", "alice")).Problem);
        Assert.Contains("already says", (await self.Update("Same.", "why", "alice")).Problem);
        Assert.Equal("Same.", File.ReadAllText(SelfPath));
    }

    [Fact]
    public async Task Rollback_puts_an_old_version_back_as_a_new_version()
    {
        using var db = Test.Db();
        File.WriteAllText(SelfPath, "Original.");
        var self = Self(db);
        await self.Update("Changed.", "Trying something.", "alice");
        int seedId = db.SelfVersions.Single(v => v.Source == "seed").Id;

        Assert.Null(await self.Rollback(seedId));

        Assert.Equal("Original.", File.ReadAllText(SelfPath).Trim());
        Assert.Equal(3, db.SelfVersions.Count());
        Assert.Equal("rollback", db.SelfVersions.OrderByDescending(v => v.Id).First().Source);
        Assert.Contains("no version", await self.Rollback(999));
    }
}
