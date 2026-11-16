using ALICE.Server.Data;
using Microsoft.EntityFrameworkCore;
using OpenAI.Chat;

var builder = WebApplication.CreateBuilder(args);
// Add services to the container.

builder.Services.AddControllers();
builder.Services.AddOpenApi();

builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var model = config["OpenAI:Model"] ?? 
    throw new InvalidOperationException("OpenAI:Model is not set");
    var apiKey = config["OpenAI:ApiKey"] ?? 
    throw new InvalidOperationException("OpenAI:ApiKey is not set");
    return new ChatClient(model, apiKey);
});

// ALICE's memory: the ALICE_Memory Postgres database.
builder.Services.AddDbContext<AliceDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Alice")
        ?? throw new InvalidOperationException("ConnectionStrings:Alice is not set")));

var app = builder.Build();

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
