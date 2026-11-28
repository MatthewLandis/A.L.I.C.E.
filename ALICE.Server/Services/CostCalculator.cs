namespace ALICE.Server.Services;

// Turns token counts into an estimated dollar cost, using the prices in appsettings.json:
//
//   "OpenAI": {
//     "Pricing": {
//       "InputPerMillion": 0.0,        $ per 1,000,000 normal input tokens
//       "CachedInputPerMillion": 0.0,  $ per 1,000,000 cached input tokens
//       "OutputPerMillion": 0.0,       $ per 1,000,000 output tokens (reasoning counts as output)
//       "WebSearchPerThousand": 0.0,   $ per 1,000 web searches
//       "PerImage": 0.0                $ per generated image
//     }
//   }
//
// Copy the real numbers from OpenAI's pricing page; until InputPerMillion is filled in, the cost is "unknown".
public static class CostCalculator
{
    public static decimal? Estimate(IConfiguration pricing,
        int inputTokens, int cachedTokens, int outputTokens, int webSearches, int images)
    {
        decimal? input = pricing.GetValue<decimal?>("InputPerMillion");
        if (input is null)
            return null;

        decimal cached = pricing.GetValue<decimal?>("CachedInputPerMillion") ?? input.Value;
        decimal output = pricing.GetValue<decimal?>("OutputPerMillion") ?? 0;
        decimal search = pricing.GetValue<decimal?>("WebSearchPerThousand") ?? 0;
        decimal image = pricing.GetValue<decimal?>("PerImage") ?? 0;

        // Cached tokens are part of the input count, so the "normal" input is what's left over.
        int uncached = Math.Max(0, inputTokens - cachedTokens);

        return uncached * input.Value / 1_000_000m
             + cachedTokens * cached / 1_000_000m
             + outputTokens * output / 1_000_000m
             + webSearches * search / 1_000m
             + images * image;
    }
}
