using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace ALICE.Server.Services;

// ======================================================================================
// Claude, ALICE's coding agent. Three small pieces:
//
//  AgentWorkerHost   starts the TypeScript worker (alice.agent) when ALICE's server starts,
//                    hands it the Anthropic API key, and restarts it if it stops.
//  ClaudeAgentClient talks to the worker: start a task and stream its events, answer approvals.
//  ApprovalBroker    approval cards that ALICE's server itself asks (e.g. "start this task?").
// ======================================================================================

// Settings from appsettings.json → "Agent".
public class AgentSettings
{
    public int Port { get; set; } = 5299;
    public string Model { get; set; } = "claude-opus-5-5";
    public decimal MaxBudgetUsd { get; set; } = 10m;  // per task; Claude stops if it would spend more
    public int MaxTurns { get; set; } = 40;
    public string AppUrl { get; set; } = "https://localhost:65476"; // the running app Claude can screenshot

    // A new random secret every time the server starts: only ALICE's server can talk to the worker.
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
}

public class AgentWorkerHost(AgentSettings settings, IConfiguration config, IWebHostEnvironment env, ILogger<AgentWorkerHost> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? apiKey = config["Anthropic:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            logger.LogWarning("Anthropic:ApiKey is not set, so Claude (the coding agent) is turned off.");
            return;
        }

        // ALICE.Server lives in <repo>/ALICE.Server, the worker in <repo>/alice.agent.
        string repo = Path.GetFullPath(Path.Combine(env.ContentRootPath, ".."));
        string workerFolder = Path.Combine(repo, "alice.agent");

        while (!stoppingToken.IsCancellationRequested)
        {
            var start = new ProcessStartInfo("node", "src/server.ts")
            {
                WorkingDirectory = workerFolder,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.Environment["ANTHROPIC_API_KEY"] = apiKey;
            start.Environment["ALICE_AGENT_TOKEN"] = settings.Token;
            start.Environment["ALICE_AGENT_PORT"] = settings.Port.ToString();
            start.Environment["ALICE_WORKSPACE"] = repo;
            start.Environment["ALICE_AGENT_MODEL"] = settings.Model;
            start.Environment["ALICE_AGENT_MAX_BUDGET_USD"] = settings.MaxBudgetUsd.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["ALICE_AGENT_MAX_TURNS"] = settings.MaxTurns.ToString();
            start.Environment["ALICE_APP_URL"] = settings.AppUrl;
            // The worker watches this process and exits if it disappears (even if killed without warning).
            start.Environment["ALICE_PARENT_PID"] = Environment.ProcessId.ToString();

            try
            {
                using Process worker = Process.Start(start)!;
                worker.OutputDataReceived += (_, e) => { if (e.Data is not null) logger.LogInformation("[alice.agent] {Line}", e.Data); };
                worker.ErrorDataReceived += (_, e) => { if (e.Data is not null) logger.LogWarning("[alice.agent] {Line}", e.Data); };
                worker.BeginOutputReadLine();
                worker.BeginErrorReadLine();

                // When ALICE's server stops, stop the worker (and any Claude it started) too.
                using var stop = stoppingToken.Register(() => { try { worker.Kill(entireProcessTree: true); } catch { } });
                await worker.WaitForExitAsync(stoppingToken);
                logger.LogWarning("alice.agent stopped (exit code {Code}); restarting in 5 seconds.", worker.ExitCode);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not start alice.agent (is Node.js installed, and did you run npm install in alice.agent?).");
            }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ContinueWith(_ => { });
        }
    }
}

// The final report when Claude finishes a task.
// SessionId: Claude's session for this task, to continue it next time.
public record AgentResult(string Report, bool IsError, decimal CostUsd, int Turns, string? SessionId);

public class ClaudeAgentClient(AgentSettings settings, IHttpClientFactory httpFactory)
{
    private HttpClient Http()
    {
        HttpClient http = httpFactory.CreateClient("alice.agent");
        http.BaseAddress = new Uri($"http://127.0.0.1:{settings.Port}");
        http.Timeout = Timeout.InfiniteTimeSpan;   // tasks can take many minutes (waiting for your approvals)
        http.DefaultRequestHeaders.Add("x-alice-token", settings.Token);
        return http;
    }

    // Runs one task. Every event from the worker (progress, approval, approval_done) is passed to onEvent;
    // the final "done" event becomes the returned result. resume = an earlier task's session to continue.
    public async Task<AgentResult> RunTask(string task, string? resume, bool planFirst, Func<JsonElement, Task> onEvent, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/tasks") { Content = JsonContent.Create(new { task, resume, planFirst }) };
        using HttpResponseMessage response = await Http().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancel));
        while (await reader.ReadLineAsync(cancel) is string line)
        {
            if (!line.StartsWith("data: "))
                continue;
            JsonElement e = JsonDocument.Parse(line["data: ".Length..]).RootElement.Clone();
            switch (e.GetProperty("type").GetString())
            {
                case "done":
                    return new AgentResult(
                        e.GetProperty("report").GetString() ?? "",
                        e.GetProperty("isError").GetBoolean(),
                        e.GetProperty("costUsd").GetDecimal(),
                        e.GetProperty("turns").GetInt32(),
                        e.TryGetProperty("sessionId", out var s) ? s.GetString() : null);
                case "error":
                    throw new InvalidOperationException("Claude failed: " + e.GetProperty("message").GetString());
                default:
                    await onEvent(e);
                    break;
            }
        }
        throw new InvalidOperationException("Claude's worker stopped before finishing the task.");
    }

    // Your answer to one of Claude's approval cards. False if the worker doesn't know that card.
    public async Task<bool> Answer(string approvalId, bool approve, bool allEditsToFile = false, string? feedback = null)
    {
        try
        {
            using HttpResponseMessage response = await Http().PostAsJsonAsync($"/approvals/{approvalId}", new { approve, allEditsToFile, feedback });
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    // Puts back the files one Claude task changed. Returns { restored, removed, skipped },
    // or null if the worker doesn't know that task (already undone, or never changed anything).
    // Throws with the worker's reason if it refuses (e.g. the task is still running).
    public async Task<UndoResult?> Undo(string undoId)
    {
        using HttpResponseMessage response = await Http().PostAsync($"/undo/{undoId}", null);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<UndoResult>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    public async Task<bool> IsRunning()
    {
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using HttpResponseMessage response = await Http().GetAsync("/health", cancel.Token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}

// Approval cards that ALICE's server asks itself (not Claude's), e.g. "Start this Claude task?".
// Shared by all requests (singleton): the card is created in one request and answered in another.
public class ApprovalBroker
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> waiting = new();

    // Creates a card and returns its id plus a task that completes when you answer (false if cancelled).
    public (string Id, Task<bool> Answer) Ask(CancellationToken cancel)
    {
        string id = Guid.NewGuid().ToString();
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = answer;
        cancel.Register(() => { if (waiting.TryRemove(id, out var a)) a.TrySetResult(false); });
        return (id, answer.Task);
    }

    // True if this was one of ours.
    public bool TryAnswer(string id, bool approve)
    {
        if (!waiting.TryRemove(id, out var answer))
            return false;
        answer.TrySetResult(approve);
        return true;
    }
}
