using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Services;

// Keeps count of the paid tools (an interface so tests can use a fake).
public interface IPaidToolUsage
{
    // Records a use BEFORE the request is sent, so a failed or stopped one counts too.
    // Returns its id, or null when this month's limit is reached (then nothing may be sent).
    Task<int?> Start(string tool);
    // Adds what it cost, once that's known.
    Task Finish(int id, decimal? cost);
}

// Limits: appsettings.json, OpenAI:Search:MaxPerMonth and OpenAI:Images:MaxPerMonth (0 or missing = off).
// Each use gets its own database connection, so a problem here can't stop her reply from being saved.
public class PaidToolUsage(IServiceScopeFactory scopes, IConfiguration config) : IPaidToolUsage
{
    // One at a time, so two chats can't both take the last use of the month.
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<int?> Start(string tool)
    {
        int max = config.GetValue<int>(tool == Prompts.PaidTools.SearchName ? "OpenAI:Search:MaxPerMonth" : "OpenAI:Images:MaxPerMonth");
        await gate.WaitAsync();
        try
        {
            using IServiceScope scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AliceDbContext>();
            DateTime month = MonthStart(DateTime.UtcNow);
            if (await db.PaidToolUses.CountAsync(u => u.Tool == tool && u.UsedAt >= month) >= max)
                return null;
            var use = new PaidToolUse { Tool = tool };
            db.PaidToolUses.Add(use);
            await db.SaveChangesAsync();
            return use.Id;
        }
        finally { gate.Release(); }
    }

    public async Task Finish(int id, decimal? cost)
    {
        using IServiceScope scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AliceDbContext>();
        if (await db.PaidToolUses.FindAsync(id) is { } use)
        {
            use.CostUsd = cost;
            await db.SaveChangesAsync();
        }
    }

    // Months are counted in UTC, like the saved times.
    public static DateTime MonthStart(DateTime utc) => new(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
}
