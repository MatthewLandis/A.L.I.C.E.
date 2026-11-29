namespace ALICE.Server.Data;

// One use of a paid OpenAI tool (web search or image) by her own model. Counts toward the monthly limits and
// the cost on the Memory page. It isn't linked to a chat, so temporary and deleted chats count too, and it
// never stores what was searched or drawn. Becomes the "PaidToolUses" table.
public class PaidToolUse
{
    public int Id { get; set; }
    public string Tool { get; set; } = "";     // "web_search" or "create_image"
    public DateTime UsedAt { get; set; } = DateTime.UtcNow;
    public decimal? CostUsd { get; set; }      // estimated; null = unknown (e.g. it failed or was stopped)
}
