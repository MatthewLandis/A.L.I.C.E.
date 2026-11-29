using ALICE.Server.Data;
using ALICE.Server.Services;
using ALICE.Server.Brain;
using Microsoft.EntityFrameworkCore;
using System.ClientModel;
using OpenAI.Responses;

var builder = WebApplication.CreateBuilder(args);
// Add services to the container.

builder.Services.AddControllers();
builder.Services.AddOpenApi();

// ALICE's brain: OpenAI's Responses API. The model name is passed with each request.
_ = builder.Configuration["OpenAI:Model"]
    ?? throw new InvalidOperationException("OpenAI:Model is not set");
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var apiKey = config["OpenAI:ApiKey"] ??
    throw new InvalidOperationException("OpenAI:ApiKey is not set");
    // Images can take a while to make, so allow up to 3 minutes per OpenAI call (default is 100 seconds).
    return new ResponsesClient(
        new ApiKeyCredential(apiKey),
        new ResponsesClientOptions { NetworkTimeout = TimeSpan.FromMinutes(3) });
});

// ALICE's own model, run by Ollama on this computer (Services/OllamaChat.cs). When "Ollama:Enabled" is true,
// her chat replies come from it; OpenAI still does summaries, the journal, memory clean-up, embeddings,
// web search and images.
var ollamaSettings = new OllamaSettings();
builder.Configuration.GetSection("Ollama").Bind(ollamaSettings);
builder.Services.AddSingleton(ollamaSettings);
// A long first reply includes loading her into the GPU, so allow 5 minutes.
builder.Services.AddHttpClient<OllamaChat>(http => http.Timeout = TimeSpan.FromMinutes(5));

// Web search and images for her own model: paid OpenAI tools, with monthly limits (Services/PaidToolSession.cs).
builder.Services.AddSingleton<IOpenAITools, OpenAITools>();
builder.Services.AddSingleton<IPaidToolUsage, PaidToolUsage>();
builder.Services.AddScoped<PaidToolChooser>();   // decides when to use them

// DEWEY, ALICE's organizer: his own chats, on his own model in Ollama (Brain/Dewey/).
var deweySettings = new DeweySettings();
builder.Configuration.GetSection("Dewey").Bind(deweySettings);
builder.Services.AddSingleton(deweySettings);
builder.Services.AddScoped(sp => new DeweyChat(
    sp.GetRequiredService<AliceDbContext>(),
    sp.GetRequiredService<OllamaChat>(),
    deweySettings,
    Path.Combine(builder.Environment.ContentRootPath, "Brain", "Dewey", "dewey.md")));
// His inspection (finds things, changes nothing) and the code that applies a card you approve.
// His disk report looks at Ollama's models and <repo>/training (read-only).
builder.Services.AddScoped(sp => new DeweyDiskCheck(
    sp.GetRequiredService<OllamaChat>(), ollamaSettings, deweySettings,
    Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "training"))));
// His model's one judgment: can two facts both be true? (DeweyJudge)
builder.Services.AddScoped<DeweyJudge>();
builder.Services.AddScoped(sp => new DeweyInspector(
    sp.GetRequiredService<AliceDbContext>(), sp.GetRequiredService<DeweyDiskCheck>(),
    sp.GetRequiredService<DeweyJudge>().Conflicts));
// His nightly inspection, run by JournalJob (Brain/Journal/DailyJournal.cs) once a day.
builder.Services.AddScoped(sp => new DeweyNightly(
    sp.GetRequiredService<AliceDbContext>(), sp.GetRequiredService<DeweyInspector>(), TimeZoneInfo.Local));
builder.Services.AddScoped(sp => new DeweyFixes(
    sp.GetRequiredService<AliceDbContext>(), sp.GetRequiredService<MemoryService>(), sp.GetRequiredService<DeweyDiskCheck>()));

// ALICE's helpers. "Scoped" = a fresh one for every request (they keep per-request totals and notes).
builder.Services.AddScoped<OpenAIService>();
builder.Services.AddScoped<IMemoryAI>(sp => sp.GetRequiredService<OpenAIService>());
builder.Services.AddScoped<MemoryService>();
builder.Services.AddScoped<HistoryService>();
builder.Services.AddScoped<IHistorySearch>(sp => sp.GetRequiredService<HistoryService>());
builder.Services.AddScoped<ChatPipeline>();
// Meaning search: turns text into embeddings (shared, one instance), and a background job
// that fills in embeddings for any message that doesn't have one yet.
builder.Services.AddSingleton<IEmbedder, EmbeddingService>();
builder.Services.AddHostedService<EmbeddingBackfill>();

// Claude, the coding agent: settings, the worker process (alice.agent), and approval cards.
var agentSettings = new AgentSettings();
builder.Configuration.GetSection("Agent").Bind(agentSettings);
builder.Services.AddSingleton(agentSettings);
builder.Services.AddHttpClient();
builder.Services.AddSingleton<ClaudeAgentClient>();
builder.Services.AddSingleton<ApprovalBroker>();
builder.Services.AddHostedService<AgentWorkerHost>();

// Claude's second opinion (consult_claude): calls the Claude API directly, with the same model
// as the coding agent. Turned off (IsAvailable = false) when there's no Anthropic API key.
var criticSettings = new CriticSettings();
builder.Configuration.GetSection("Critic").Bind(criticSettings);
builder.Services.AddSingleton(criticSettings);
builder.Services.AddSingleton<IClaudeCritic>(sp =>
{
    string? key = sp.GetRequiredService<IConfiguration>()["Anthropic:ApiKey"];
    var client = string.IsNullOrWhiteSpace(key) ? null : new Anthropic.AnthropicClient { ApiKey = key };
    return new ClaudeCritic(client, agentSettings, criticSettings, sp.GetRequiredService<ILogger<ClaudeCritic>>());
});
// ALICE's identity: Brain/Identity/core.md (yours, fixed) + self.md (hers, evolving), joined by her callosum
// and re-read when they change.
// SelfModel is how self.md gets changed, keeping every version. Also her read-only view of her own project.
builder.Services.AddSingleton(new Callosum(
    Path.Combine(builder.Environment.ContentRootPath, "Brain", "Identity")));
builder.Services.AddScoped(sp => new SelfModel(
    sp.GetRequiredService<AliceDbContext>(),
    sp.GetRequiredService<Callosum>().SelfPath,
    sp.GetRequiredService<ILogger<SelfModel>>()));
builder.Services.AddSingleton(new SelfFiles(Path.Combine(builder.Environment.ContentRootPath, "..")));

// ALICE's daily journal: after each day, she writes down what she noticed (Brain/Journal/DailyJournal.cs).
// Days follow this computer's time zone.
builder.Services.AddScoped(sp => new DailyJournal(
    sp.GetRequiredService<AliceDbContext>(),
    sp.GetRequiredService<OpenAIService>(),
    () => sp.GetRequiredService<Callosum>().Identity,
    TimeZoneInfo.Local,
    sp.GetRequiredService<ILogger<DailyJournal>>()));
// Her weekly reflection: once a week is over, she may change self.md on her own (Brain/Reflection/).
builder.Services.AddScoped(sp => new WeeklyReflection(
    sp.GetRequiredService<AliceDbContext>(),
    sp.GetRequiredService<OpenAIService>(),
    sp.GetRequiredService<SelfModel>(),
    () => sp.GetRequiredService<Callosum>().Core,
    TimeZoneInfo.Local,
    sp.GetRequiredService<ILogger<WeeklyReflection>>()));
builder.Services.AddHostedService<JournalJob>();

// One shared set of per-conversation locks for the whole server.
builder.Services.AddSingleton<ConversationLocks>();

// ALICE's memory: the ALICE_Memory Postgres database.
builder.Services.AddDbContext<AliceDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Alice")
        ?? throw new InvalidOperationException("ConnectionStrings:Alice is not set"),
        npgsql => npgsql.UseVector()));   // lets EF Core read and write pgvector columns

var app = builder.Build();

// Record self.md as a version if it's new or was edited by hand while the server was off.
// If the database isn't reachable yet, this just tries again before her next self change.
using (var scope = app.Services.CreateScope())
{
    try { await scope.ServiceProvider.GetRequiredService<SelfModel>().Sync(); }
    catch (Exception ex) { app.Logger.LogWarning("Couldn't record self.md's version at startup: {Reason}", ex.Message); }
}

app.UseDefaultFiles();
app.MapStaticAssets();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseAuthorization();

app.MapControllers();

app.MapFallbackToFile("/index.html");

app.Run();
