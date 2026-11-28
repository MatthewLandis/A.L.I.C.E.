using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using ALICE.Server.Prompts;
using ALICE.Server.Brain;

namespace ALICE.Server.Services;

// ======================================================================================
// Claude's second opinion (consult_claude). ALICE sends her draft answer; Claude checks it
// and says whether it agrees, would add something, or disagrees.
//
// This calls the Claude API directly. It does NOT use alice.agent: that worker is a coding
// agent with file tools and approval cards, and a second opinion needs none of that.
// ======================================================================================

// What ALICE sends: the user's facts and recent chat (context), the question, and her draft.
public record CritiqueRequest(string Context, string Question, string Draft, string Reason);

public record CritiquePoint(
    string Claim, string Issue, string Severity,
    [property: JsonPropertyName("how_to_check")] string HowToCheck);

// Claude's answer (matches CriticPrompt.Schema).
public record Critique(
    [property: JsonPropertyName("own_answer")] string OwnAnswer,
    string Verdict,               // "agree", "adds" or "disagree"
    List<CritiquePoint> Points,
    string Note)                  // what the user sees on the "Claude adds" card (empty when Claude agrees)
{
    // The card is shown for any addition or disagreement.
    public bool ShouldShow => Verdict != "agree" && !string.IsNullOrWhiteSpace(Note);
}

public record CritiqueResult(Critique Critique, decimal CostUsd);

// An interface so the tests can use a fake instead of calling Claude.
public interface IClaudeCritic
{
    bool IsAvailable { get; }   // false when there's no Anthropic API key
    Task<CritiqueResult?> Review(CritiqueRequest request, CancellationToken cancel);   // null = no opinion (error, refusal)
}

// Settings from appsettings.json → "Critic". The model is the same one Claude uses for coding (Agent:Model).
public class CriticSettings
{
    public string Effort { get; set; } = "high";
    public decimal InputPerMillion { get; set; } = 4m;    // claude-opus-5-5 prices, US dollars
    public decimal OutputPerMillion { get; set; } = 20m;
}

public class ClaudeCritic(AnthropicClient? client, AgentSettings agent, CriticSettings settings, ILogger<ClaudeCritic> logger)
    : IClaudeCritic
{
    // The API needs some limit; this is the model's own maximum, so in practice there's none.
    private const int MaxOutputTokens = 128_000;

    private static readonly Dictionary<string, JsonElement> Schema =
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(CriticPrompt.Schema)!;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public bool IsAvailable => client is not null;

    public async Task<CritiqueResult?> Review(CritiqueRequest request, CancellationToken cancel)
    {
        if (client is null)
            return null;

        var parameters = new MessageCreateParams
        {
            Model = agent.Model,
            MaxTokens = MaxOutputTokens,
            System = CriticPrompt.Instructions,
            Thinking = new BetaThinkingConfigAdaptive(),
            OutputConfig = new BetaOutputConfig
            {
                Effort = ParseEffort(settings.Effort),
                Format = new BetaJsonOutputFormat { Schema = Schema },
            },
            // If a safety check declines the request, the API retries it on a suitable fallback model.
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            Messages = [new BetaUserMessageParam { Content = BuildInput(request) }],
        };

        try
        {
            // Streamed (with a high output limit, a single non-streamed call could time out).
            var text = new StringBuilder();
            long inputTokens = 0, outputTokens = 0;
            string? stopReason = null;
            await foreach (var e in client.Beta.Messages.CreateStreaming(parameters, cancel))
            {
                if (e.TryPickStart(out var start))
                    inputTokens = start.Message.Usage.InputTokens;
                else if (e.TryPickContentBlockDelta(out var delta) && delta.Delta.TryPickText(out var piece))
                    text.Append(piece.Text);
                else if (e.TryPickDelta(out var end))
                {
                    outputTokens = end.Usage.OutputTokens;
                    stopReason = end.Delta.StopReason?.ToString();
                }
            }

            decimal cost = (inputTokens * settings.InputPerMillion + outputTokens * settings.OutputPerMillion) / 1_000_000m;
            if (stopReason is not null && stopReason.Contains("refusal", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Claude declined to give a second opinion.");
                return null;
            }

            Critique? critique = JsonSerializer.Deserialize<Critique>(text.ToString(), JsonOptions);
            if (critique is null)
                return null;
            logger.LogInformation("Claude's second opinion: {Verdict} ({In:N0} in, {Out:N0} out, ~${Cost:0.0000}).",
                critique.Verdict, inputTokens, outputTokens, cost);
            return new CritiqueResult(critique with { Points = critique.Points ?? [] }, cost);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Claude's second opinion failed.");
            return null;
        }
    }

    // The question and the draft go last; the (long) context first.
    public static string BuildInput(CritiqueRequest r) =>
        r.Context + "\n\n" +
        $"<question>\n{ReferenceData.Clean(r.Question)}\n</question>\n\n" +
        $"<draft>\n{ReferenceData.Clean(r.Draft)}\n</draft>\n\n" +
        $"Why ALICE is asking: {ReferenceData.Clean(r.Reason)}";

    private static Effort ParseEffort(string effort) => effort.ToLowerInvariant() switch
    {
        "low" => Anthropic.Models.Beta.Messages.Effort.Low,
        "medium" => Anthropic.Models.Beta.Messages.Effort.Medium,
        "xhigh" => Anthropic.Models.Beta.Messages.Effort.Xhigh,
        "max" => Anthropic.Models.Beta.Messages.Effort.Max,
        _ => Anthropic.Models.Beta.Messages.Effort.High,
    };
}
