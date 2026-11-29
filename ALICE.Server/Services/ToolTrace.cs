using System.Text.Json;
using ALICE.Server.Prompts;
using ALICE.Server.Brain;

namespace ALICE.Server.Services;

// The tool trace under each reply ("Web search ×2 · Read file ×3 · Second opinion").
// Every tool ALICE uses becomes one "tool_use" event: shown live, and saved with her reply.
//
// Privacy: the trace never repeats fact text or search words. Erasing something (forget with erase,
// erase_history) cleans messages and summaries, not this log, so anything personal stays out of it.
public static class ToolTrace
{
    public record Use(string Tool, string Label, string? Detail);

    public static Use WebSearch() => new("web_search", "Web search", null);
    public static Use Image() => new("image", "Image", null);

    // One of the tools our server runs, described from its arguments.
    public static Use Describe(string name, BinaryData arguments)
    {
        JsonElement args;
        try { args = JsonDocument.Parse(arguments).RootElement.Clone(); }
        catch (JsonException) { args = default; }

        string? Str(string key) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int? Int(string key) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.TryGetInt32(out int i) ? i : null;

        return name switch
        {
            MemoryTools.Name => new(name, "Saved fact", null),
            MemoryTools.UpdateName => new(name, "Updated fact", Int("id") is int u ? $"fact [{u}]" : null),
            MemoryTools.ForgetName => new(name, "Forgot fact", Int("id") is int f ? $"fact [{f}]" : null),
            HistoryTools.SearchName => new(name, "Searched past chats", null),
            PaidTools.SearchName => WebSearch(),
            PaidTools.ImageName => Image(),
            HistoryTools.EraseName => new(name, "Erased from past chats", null),
            SelfFileTools.Name when Str("action") == "list" => new("list_folder", "Listed folder", Path(Str("path"))),
            SelfFileTools.Name => new("read_file", "Read file", Path(Str("path"))),
            ConsultTools.Name => new(name, "Second opinion", null),
            ClaudeTools.Name => new(name, "Coding task for Claude", null),
            _ => new(name, name, null),
        };
    }

    // A second opinion's trace line also says what Claude concluded.
    public static Use WithVerdict(Use use, string? verdict) =>
        verdict is null ? use : use with { Detail = $"Claude: {verdict}" };

    private static string Path(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "(project folder)" : path.Trim().Replace('\\', '/');
}
