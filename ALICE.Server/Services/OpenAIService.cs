using System.Text.Json;
using System.Text.Json.Serialization;
using OpenAI.Responses;
using ALICE.Server.Data;
using ALICE.Server.Brain;

namespace ALICE.Server.Services;

// The AI calls MemoryService needs. It's an interface so the tests can use a fake
// instead of calling OpenAI (see ALICE.Server.Tests).
public interface IMemoryAI
{
    Task<List<MemoryChange>> SuggestCleanup(List<Memory> memories);
    Task<List<Redaction>> Redact(string fact, List<MessageText> messages);
    Task<string?> EraseFromSummary(string summary, string fact);
}

// The AI call DailyJournal needs (an interface so tests can use a fake).
public interface IJournalAI
{
    // input = her identity, facts, yesterday's entry and the day's messages, already put together.
    // Returns the entry plus the day's disagreements (null if the reply couldn't be read).
    Task<JournalResult?> WriteJournal(string input);
}

// The AI call WeeklyReflection needs (an interface so tests can use a fake).
public interface IReflectionAI
{
    // input = her core, self.md, the week's journal and disagreements, already put together.
    // Returns her reflection and whether to change self.md (null if the reply couldn't be read).
    Task<ReflectionResult?> Reflect(string input);
}

// What the reflection call returns (shape: ReflectionPrompt.Schema).
public record ReflectionResult(
    [property: JsonPropertyName("reflection")] string Reflection,
    [property: JsonPropertyName("change")] bool Change,
    [property: JsonPropertyName("new_self")] string NewSelf,
    [property: JsonPropertyName("reason")] string Reason);

// What the journal call returns (shape: JournalPrompt.Schema).
public record JournalResult(
    [property: JsonPropertyName("entry")] string Entry,
    [property: JsonPropertyName("disagreements")] List<FoundDisagreement> Disagreements);

public record FoundDisagreement(
    [property: JsonPropertyName("with")] string With,
    [property: JsonPropertyName("topic")] string Topic,
    [property: JsonPropertyName("her_position")] string HerPosition,
    [property: JsonPropertyName("their_position")] string TheirPosition,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("why")] string Why);

// One suggested change from the memory clean-up: action is "update" or "forget".
public record MemoryChange(string Action, int Id, string Fact);
// A message to check for erasing, and the model's answer for it.
public record MessageText(int Id, string Text);
public record Redaction(int Id, string Text, bool Changed);

// Every call to OpenAI goes through here, so we can:
// - set the model and "don't store" in one place
// - add up the tokens used during one request (to log them, store them, and estimate the cost)
// One instance per request (registered as "scoped" in Program.cs).
public class OpenAIService(ResponsesClient client, IConfiguration config, ILogger<OpenAIService> logger) : IMemoryAI, IJournalAI, IReflectionAI
{
    private readonly string model = config["OpenAI:Model"]!;
    public string Model => model;

    // Token totals for this request (all calls added together).
    public int Calls { get; private set; }
    public int InputTokens { get; private set; }
    public int CachedTokens { get; private set; }
    public int OutputTokens { get; private set; }
    public int ReasoningTokens { get; private set; }

    // cancel: stops the request midway (e.g. you pressed Stop), so no more tokens are spent.
    public async Task<ResponseResult> RespondAsync(CreateResponseOptions options, CancellationToken cancel = default)
    {
        Prepare(options);
        options.StreamingEnabled = false;
        ResponseResult response = await client.CreateResponseAsync(options, cancel);
        Track(response);
        return response;
    }

    // Same as RespondAsync, but hands each piece of text to onDelta the moment it arrives
    // (that's what makes ALICE's reply appear word by word in the browser).
    public async Task<ResponseResult> RespondStreamingAsync(CreateResponseOptions options, Func<string, Task> onDelta,
        CancellationToken cancel = default)
    {
        Prepare(options);
        options.StreamingEnabled = true;   // the SDK requires this flag for streaming calls
        await foreach (StreamingResponseUpdate update in await client.CreateResponseStreamingAsync(options, cancel))
        {
            switch (update)
            {
                case StreamingResponseOutputTextDeltaUpdate delta:
                    await onDelta(delta.Delta);
                    break;
                case StreamingResponseCompletedUpdate completed:
                    Track(completed.Response);
                    return completed.Response;   // the full response: tool calls, images, usage
                case StreamingResponseFailedUpdate failed:
                    throw new InvalidOperationException($"OpenAI failed: {failed.Response?.Error?.Message}");
                case StreamingResponseIncompleteUpdate incomplete:
                    throw new InvalidOperationException($"OpenAI stopped early: {incomplete.Response?.IncompleteStatusDetails?.Reason}");
                case StreamingResponseErrorUpdate error:
                    throw new InvalidOperationException($"OpenAI error: {error.Message}");
            }
        }
        throw new InvalidOperationException("OpenAI stream ended without a response.");
    }

    // Merge the old summary with some older messages into one new summary.
    public async Task<string> Summarize(string? summary, List<Message> older)
    {
        string transcript = string.Join("\n", older.Select(m => $"{m.Role}: {m.Text}"));
        string input = $"Current summary:\n{summary ?? "(empty)"}\n\nOlder messages:\n{transcript}";
        return await AskSimple(SummaryPrompt.Instructions, input);
    }

    // Write one day's journal entry and list its disagreements.
    // Medium effort: noticing patterns and judging her own mistakes honestly needs some thought.
    public Task<JournalResult?> WriteJournal(string input) =>
        AskJson<JournalResult>(JournalPrompt.Instructions, input, "journal", JournalPrompt.Schema,
            ResponseReasoningEffortLevel.Medium);

    // The weekly reflection. High effort: it's once a week, and it decides whether she changes who she is.
    public Task<ReflectionResult?> Reflect(string input) =>
        AskJson<ReflectionResult>(ReflectionPrompt.Instructions, input, "reflection", ReflectionPrompt.Schema,
            ResponseReasoningEffortLevel.High);

    // Rewrite a summary with one fact removed. Returns null if nothing is left.
    public async Task<string?> EraseFromSummary(string summary, string fact)
    {
        string result = await AskSimple(ErasePrompt.SummaryInstructions,
            $"Summary:\n{summary}\n\nErase this information:\n{fact}");
        return result.Trim() == "(empty)" ? null : result;
    }

    // Ask for memory clean-up suggestions. The reply is forced to match ConsolidationPrompt.Schema.
    public async Task<List<MemoryChange>> SuggestCleanup(List<Memory> memories)
    {
        string list = string.Join("\n", memories.Select(m => $"[{m.Id}] (saved {m.CreatedAt:yyyy-MM-dd}) {m.Fact}"));
        var result = await AskJson<CleanupResult>(ConsolidationPrompt.Instructions, "Facts:\n" + list,
            "memory_changes", ConsolidationPrompt.Schema);
        return result?.Changes ?? [];
    }

    // Ask which messages mention the fact, and get them back with only those words replaced by [erased].
    public async Task<List<Redaction>> Redact(string fact, List<MessageText> messages)
    {
        if (messages.Count == 0)
            return [];
        string input = $"Information to erase:\n{fact}\n\nMessages (JSON):\n{JsonSerializer.Serialize(messages)}";
        var result = await AskJson<RedactResult>(ErasePrompt.RedactInstructions, input,
            "redactions", ErasePrompt.RedactSchema);
        return result?.Messages ?? [];
    }

    // Estimated cost in US dollars of everything this request used, from the prices in appsettings.json.
    // Returns null when the prices haven't been filled in.
    public decimal? EstimateCost(int webSearches, int images) =>
        CostCalculator.Estimate(config.GetSection("OpenAI:Pricing"),
            InputTokens, CachedTokens, OutputTokens, webSearches, images);

    public void LogUsage(decimal? cost)
    {
        logger.LogInformation(
            "Tokens: {In:N0} in ({Cached:N0} cached), {Out:N0} out ({Reasoning:N0} reasoning) over {Calls} OpenAI call(s). Cost: {Cost}",
            InputTokens, CachedTokens, OutputTokens, ReasoningTokens, Calls,
            cost is null ? "unknown (set OpenAI:Pricing in appsettings.json)" : $"~${cost:0.0000}");
    }

    // ---------- helpers ----------

    private void Prepare(CreateResponseOptions options)
    {
        options.Model = model;
        options.StoredOutputEnabled = false;   // OpenAI keeps no conversation state for us
    }

    private void Track(ResponseResult response)
    {
        Calls++;
        if (response.Usage is { } usage)
        {
            InputTokens += usage.InputTokenCount;
            OutputTokens += usage.OutputTokenCount;
            CachedTokens += usage.InputTokenDetails?.CachedTokenCount ?? 0;
            ReasoningTokens += usage.OutputTokenDetails?.ReasoningTokenCount ?? 0;
        }
    }

    // A one-shot call with no tools (summaries, journal entries).
    private async Task<string> AskSimple(string instructions, string input, ResponseReasoningEffortLevel? effort = null)
    {
        CreateResponseOptions options = new()
        {
            Instructions = instructions,
            InputItems = { ResponseItem.CreateUserMessageItem(input) },
            ReasoningOptions = new() { ReasoningEffortLevel = effort ?? ResponseReasoningEffortLevel.Low },
        };
        ResponseResult response = await RespondAsync(options);
        return response.GetOutputText();
    }

    // A one-shot call whose answer is forced to match a JSON schema, then read into T.
    private async Task<T?> AskJson<T>(string instructions, string input, string schemaName, string schema,
        ResponseReasoningEffortLevel? effort = null)
    {
        CreateResponseOptions options = new()
        {
            Instructions = instructions,
            InputItems = { ResponseItem.CreateUserMessageItem(input) },
            ReasoningOptions = new() { ReasoningEffortLevel = effort ?? ResponseReasoningEffortLevel.Low },
            TextOptions = new()
            {
                TextFormat = ResponseTextFormat.CreateJsonSchemaFormat(
                    schemaName, BinaryData.FromString(schema), null, jsonSchemaIsStrict: true),
            },
        };
        ResponseResult response = await RespondAsync(options);
        return JsonSerializer.Deserialize<T>(response.GetOutputText(), JsonOptions);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private record CleanupResult(List<MemoryChange> Changes);
    private record RedactResult(List<Redaction> Messages);
}
