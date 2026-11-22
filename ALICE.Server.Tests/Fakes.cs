using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ALICE.Server.Data;
using ALICE.Server.Services;
using ALICE.Server.Brain;

namespace ALICE.Server.Tests;

// Helpers shared by the tests.
public static class Test
{
    // A fresh, empty, in-memory database for each test (no Postgres needed).
    public static AliceDbContext Db() =>
        new(new DbContextOptionsBuilder<AliceDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    public static MemoryService Memory(AliceDbContext db, FakeAI? ai = null, FakeHistory? history = null) =>
        new(db, ai ?? new FakeAI(), history ?? new FakeHistory(), NullLogger<MemoryService>.Instance);

    // Tool arguments arrive from OpenAI as JSON text.
    public static BinaryData Args(string json) => BinaryData.FromString(json);
}

// Pretends to be OpenAI: returns whatever the test sets up, and records what was asked.
public class FakeAI : IMemoryAI
{
    public List<MemoryChange> CleanupAnswer { get; set; } = [];
    public Func<string, List<MessageText>, List<Redaction>> RedactAnswer { get; set; } =
        (_, messages) => messages.Select(m => new Redaction(m.Id, m.Text, false)).ToList();

    public int CleanupCalls { get; private set; }
    public List<int> RedactedIdsAsked { get; } = [];
    public int SummaryRewrites { get; private set; }

    public Task<List<MemoryChange>> SuggestCleanup(List<Memory> memories)
    {
        CleanupCalls++;
        return Task.FromResult(CleanupAnswer);
    }

    public Task<List<Redaction>> Redact(string fact, List<MessageText> messages)
    {
        RedactedIdsAsked.AddRange(messages.Select(m => m.Id));
        return Task.FromResult(RedactAnswer(fact, messages));
    }

    public Task<string?> EraseFromSummary(string summary, string fact)
    {
        SummaryRewrites++;
        return Task.FromResult<string?>("summary without it");
    }
}

// Pretends to be the full-text search: returns the Ids the test sets up.
public class FakeHistory : IHistorySearch
{
    public List<int> Mentions { get; set; } = [];
    public Task<List<int>> FindMentions(string text, int limit) => Task.FromResult(Mentions.Take(limit).ToList());
}
