using Microsoft.Extensions.Logging.Abstractions;
using ALICE.Server.Data;
using ALICE.Server.Services;
using ALICE.Server.Brain;

namespace ALICE.Server.Tests;

// Pretends to be OpenAI doing the weekly reflection; records what it was given.
public class FakeReflectionAI : IReflectionAI
{
    public ReflectionResult? Answer { get; set; } = new("## What I noticed\n- A quiet week.", false, "", "");
    public List<string> Inputs { get; } = [];

    public Task<ReflectionResult?> Reflect(string input)
    {
        Inputs.Add(input);
        return Task.FromResult(Answer);
    }
}

// Once a week is over, ALICE reflects on it and may change self.md herself; every change is kept and undoable.
public class WeeklyReflectionTests : IDisposable
{
    // Monday 2026-11-16 to Sunday 2026-11-22.
    private static readonly DateOnly Start = new(2026, 11, 16);
    private static readonly DateOnly End = new(2026, 11, 22);
    private const string StartingSelf = "You are ALICE. You speak like a prophet.\n\n## How you sound\nUser: hi\nALICE: Ah.";

    private readonly string folder = Path.Combine(Path.GetTempPath(), "alice-reflection-" + Guid.NewGuid().ToString("N"));
    private string SelfPath => Path.Combine(folder, "self.md");

    public WeeklyReflectionTests()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(SelfPath, StartingSelf);
    }

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private WeeklyReflection Reflection(AliceDbContext db, FakeReflectionAI ai) =>
        new(db, ai, new SelfModel(db, SelfPath, NullLogger<SelfModel>.Instance), () => "You are A.L.I.C.E. Be honest.",
            TimeZoneInfo.Utc, NullLogger<WeeklyReflection>.Instance);

    private static void AddEntry(AliceDbContext db, DateOnly day, string text)
    {
        db.JournalEntries.Add(new JournalEntry { Day = day, Text = text, MessageCount = 3 });
        db.SaveChanges();
    }

    [Theory]
    [InlineData("2026-11-23", "2026-11-16", "2026-11-22")]   // Monday: the week that just ended
    [InlineData("2026-11-25", "2026-11-16", "2026-11-22")]   // Wednesday: still that week
    [InlineData("2026-11-22", "2026-11-09", "2026-11-15")]   // Sunday: today isn't over, so the week before
    public void The_last_finished_week_runs_Monday_to_Sunday(string today, string start, string end)
    {
        var (s, e) = WeeklyReflection.LastFinishedWeek(DateOnly.Parse(today));
        Assert.Equal(DateOnly.Parse(start), s);
        Assert.Equal(DateOnly.Parse(end), e);
    }

    [Fact]
    public async Task She_reads_only_that_weeks_journal_and_disagreements()
    {
        using var db = Test.Db();
        var ai = new FakeReflectionAI();
        AddEntry(db, Start.AddDays(-1), "Last week's entry");
        AddEntry(db, Start, "Monday: talked about rocks");
        AddEntry(db, End, "Sunday: argued about tests");
        AddEntry(db, End.AddDays(1), "Next week's entry");
        db.Disagreements.Add(new Disagreement { Day = End, With = "user", Topic = "Skipping tests", Outcome = "she_gave_in" });
        db.SaveChanges();

        Reflection? r = await Reflection(db, ai).Write(Start, End);

        Assert.NotNull(r);
        Assert.Equal(2, r.EntryCount);
        string input = Assert.Single(ai.Inputs);
        Assert.Contains("talked about rocks", input);
        Assert.Contains("argued about tests", input);
        Assert.DoesNotContain("Last week's entry", input);
        Assert.DoesNotContain("Next week's entry", input);
        Assert.Contains("Skipping tests", input);
        Assert.Contains("she_gave_in", input);
        Assert.Contains("You are A.L.I.C.E. Be honest.", input);   // her core
        Assert.Contains("You speak like a prophet.", input);       // her current self.md
    }

    [Fact]
    public async Task No_change_saves_the_reflection_and_leaves_self_md_alone()
    {
        using var db = Test.Db();
        AddEntry(db, Start, "A day.");

        Reflection? r = await Reflection(db, new FakeReflectionAI()).Write(Start, End);

        Assert.NotNull(r);
        Assert.False(r.Changed);
        Assert.Null(r.SelfVersionId);
        Assert.Single(db.Reflections);
        Assert.Equal(StartingSelf, File.ReadAllText(SelfPath));
    }

    [Fact]
    public async Task A_change_is_written_to_self_md_and_kept_as_her_version()
    {
        using var db = Test.Db();
        AddEntry(db, Start, "I gave in twice.");
        string newSelf = StartingSelf.Replace("like a prophet.", "like a prophet. You don't fold when pushed.");
        var ai = new FakeReflectionAI { Answer = new("## Decision\n- Changing it.", true, newSelf, "I gave in twice this week.") };

        Reflection? r = await Reflection(db, ai).Write(Start, End);

        Assert.NotNull(r);
        Assert.True(r.Changed);
        Assert.Equal("I gave in twice this week.", r.Reason);
        Assert.Contains("You don't fold when pushed.", File.ReadAllText(SelfPath));
        SelfVersion mine = db.SelfVersions.Single(v => v.Id == r.SelfVersionId);
        Assert.Equal("alice", mine.Source);
        Assert.Contains(db.SelfVersions, v => v.Source == "seed" && v.Text == StartingSelf);   // the old one is kept
    }

    [Fact]
    public async Task A_change_that_throws_away_most_of_self_md_is_refused()
    {
        using var db = Test.Db();
        AddEntry(db, Start, "A day.");
        var ai = new FakeReflectionAI { Answer = new("## Decision\n- Starting over.", true, "You are nice.", "Fresh start.") };

        Reflection? r = await Reflection(db, ai).Write(Start, End);

        Assert.NotNull(r);
        Assert.False(r.Changed);
        Assert.StartsWith("Not applied", r.Reason);
        Assert.Contains("Fresh start.", r.Reason);
        Assert.Equal(StartingSelf, File.ReadAllText(SelfPath));
    }

    [Fact]
    public async Task A_week_without_journal_entries_is_skipped()
    {
        using var db = Test.Db();
        var ai = new FakeReflectionAI();

        Assert.Null(await Reflection(db, ai).Write(Start, End));
        Assert.Empty(ai.Inputs);
        Assert.Empty(db.Reflections);
    }

    [Fact]
    public async Task CatchUp_skips_a_week_with_too_few_journal_entries()
    {
        using var db = Test.Db();
        AddEntry(db, Start, "One day.");
        AddEntry(db, End, "Another day.");
        var ai = new FakeReflectionAI();

        Assert.Null(await Reflection(db, ai).CatchUp(new DateTime(2026, 11, 23, 9, 0, 0, DateTimeKind.Utc)));
        Assert.Empty(ai.Inputs);
    }

    [Fact]
    public async Task CatchUp_reflects_once_per_week()
    {
        using var db = Test.Db();
        for (int i = 0; i < WeeklyReflection.MinEntries; i++)
            AddEntry(db, Start.AddDays(i), "A day.");
        var ai = new FakeReflectionAI();
        var monday = new DateTime(2026, 11, 23, 9, 0, 0, DateTimeKind.Utc);

        Assert.NotNull(await Reflection(db, ai).CatchUp(monday));
        Assert.Null(await Reflection(db, ai).CatchUp(monday.AddHours(1)));
        Assert.Single(ai.Inputs);
        Assert.Equal(End, db.Reflections.Single().WeekEnd);
    }

    [Fact]
    public async Task Preview_changes_nothing()
    {
        using var db = Test.Db();
        AddEntry(db, Start, "A day.");
        var ai = new FakeReflectionAI { Answer = new("## Decision\n- Changing it.", true, StartingSelf + "\nMore.", "Because.") };

        ReflectionResult? preview = await Reflection(db, ai).Preview(Start, End);

        Assert.NotNull(preview);
        Assert.True(preview.Change);
        Assert.Empty(db.Reflections);
        Assert.Empty(db.SelfVersions);
        Assert.Equal(StartingSelf, File.ReadAllText(SelfPath));
    }

    [Fact]
    public async Task She_sees_last_weeks_reflection_and_recent_self_changes()
    {
        using var db = Test.Db();
        db.Reflections.Add(new Reflection { WeekStart = Start.AddDays(-7), WeekEnd = End.AddDays(-7), Text = "Last week I was too soft." });
        db.SelfVersions.Add(new SelfVersion { Text = StartingSelf, Reason = "Edited by hand.", Source = "hand" });
        AddEntry(db, Start, "A day.");
        var ai = new FakeReflectionAI();

        await Reflection(db, ai).Write(Start, End);

        string input = Assert.Single(ai.Inputs);
        Assert.Contains("Last week I was too soft.", input);
        Assert.Contains("hand: Edited by hand.", input);
    }
}
