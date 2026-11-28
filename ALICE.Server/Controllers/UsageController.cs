using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Data;

namespace ALICE.Server.Controllers;

public record UsageTotals(int Replies, long InputTokens, long CachedTokens, long OutputTokens, decimal? CostUsd, int RepliesWithoutCost);

// GET /api/usage → totals over all of ALICE's replies (shown on the Memory page), plus the replies from
// chats with Claude directly (their cost counts; Claude's tokens aren't recorded, so they add 0 there).
[ApiController]
[Route("api/usage")]
public class UsageController(AliceDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<UsageTotals> Get()
    {
        var replies = db.Messages.Where(m => (m.Role == "alice" && m.InputTokens != null) || m.Role == Conversation.Claude);
        int count = await replies.CountAsync();
        int withoutCost = await replies.CountAsync(m => m.CostUsd == null);
        return new UsageTotals(
            count,
            await replies.SumAsync(m => (long)(m.InputTokens ?? 0)),
            await replies.SumAsync(m => (long)(m.CachedTokens ?? 0)),
            await replies.SumAsync(m => (long)(m.OutputTokens ?? 0)),
            count == withoutCost ? null : await replies.SumAsync(m => m.CostUsd ?? 0),
            withoutCost);
    }
}
