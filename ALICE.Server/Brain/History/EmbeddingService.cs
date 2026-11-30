using Microsoft.EntityFrameworkCore;
using OpenAI.Embeddings;
using Pgvector;
using ALICE.Server.Data;

namespace ALICE.Server.Brain;

// Turns text into an "embedding": a list of numbers that captures what the text MEANS.
// Texts about the same thing get similar numbers even with different words
// ("login bug" ≈ "authentication problem"). It's an interface so tests can use a fake.
public interface IEmbedder
{
    Task<List<Vector>> Embed(IReadOnlyList<string> texts);
}

// Uses OpenAI's embeddings API (model from appsettings.json → OpenAI:EmbeddingModel).
// Registered as a singleton: the EmbeddingClient is safe to share.
public class EmbeddingService(IConfiguration config) : IEmbedder
{
    // The model reads at most ~8,000 tokens per text; ~24,000 characters stays safely under that.
    private const int MaxChars = 24_000;

    private readonly EmbeddingClient client = new(
        config["OpenAI:EmbeddingModel"] ?? "text-embedding-3-small",
        config["OpenAI:ApiKey"] ?? throw new InvalidOperationException("OpenAI:ApiKey is not set"));

    public async Task<List<Vector>> Embed(IReadOnlyList<string> texts)
    {
        if (texts.Count == 0)
            return [];

        // Empty text isn't allowed, and very long text is cut to fit.
        var prepared = texts.Select(t => string.IsNullOrWhiteSpace(t) ? "(empty)" : t.Length > MaxChars ? t[..MaxChars] : t);

        OpenAIEmbeddingCollection result = await client.GenerateEmbeddingsAsync(prepared);
        return result.Select(e => new Vector(e.ToFloats())).ToList();
    }
}

// Runs in the background while the server is up: every few minutes it finds messages that
// don't have an embedding yet (new ones, erased ones, or ones where embedding failed) and fills them in.
public class EmbeddingBackfill(IServiceScopeFactory scopes, IEmbedder embedder, ILogger<EmbeddingBackfill> logger)
    : BackgroundService
{
    private const int BatchSize = 64;                                // texts per OpenAI call
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);   // let the server finish starting
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    int done = await FillMissing(stoppingToken);
                    if (done > 0)
                        logger.LogInformation("Embedded {Count} message(s) for meaning search.", done);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Embedding backfill failed; will try again later.");
                }
                await Task.Delay(Every, stoppingToken);
            }
        }
        // The server is shutting down: stop quietly (see JournalJob).
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task<int> FillMissing(CancellationToken stoppingToken)
    {
        // A background job has no web request, so it makes its own "scope" to get a database connection.
        using IServiceScope scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AliceDbContext>();

        int total = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var batch = db.Messages
                // (not chats with DEWEY: they stay on this computer and ALICE doesn't search them)
                .Where(m => m.Embedding == null && (m.Role == "user" || m.Role == "alice")
                            && m.Conversation.Agent == Conversation.Alice)
                .OrderBy(m => m.Id)
                .Take(BatchSize)
                .ToList();
            if (batch.Count == 0)
                break;

            List<string> texts = batch.Select(m => m.Text).ToList();
            List<Vector> vectors = await embedder.Embed(texts);
            for (int i = 0; i < batch.Count; i++)
            {
                // Meanwhile, the message may have been deleted, or its words erased or edited. Then this embedding
                // is about the old words, so it isn't saved (a changed message gets a new one on the next round).
                var entry = db.Entry(batch[i]);
                await entry.ReloadAsync(stoppingToken);
                if (entry.State == EntityState.Detached || batch[i].Text != texts[i])
                    continue;
                batch[i].Embedding = vectors[i];
                await db.SaveChangesAsync(stoppingToken);
                total++;
            }
        }
        return total;
    }
}
