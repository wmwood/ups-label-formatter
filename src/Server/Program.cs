using System.Runtime.CompilerServices;
using Hangfire;
using Hangfire.InMemory;
using Hangfire.AspNetCore;
using Server.Features.Batches;
using Server.Features.Detection;
using Server.Features.Formatting;
using Server.Features.Sources;

[assembly: InternalsVisibleTo("Server.Tests")]

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSourceDecoding();
builder.Services.AddLabelDetection();
builder.Services.AddLabelFormatting();
builder.Services.AddPrivateBatches();
builder.Services.AddSingleton<JobStorage>(_ => new InMemoryStorage(
    new InMemoryStorageOptions { MaxExpirationTime = TimeSpan.FromMinutes(10) }));
// Bind storage and activation to this host so disposing a host releases its own queue.
builder.Services.AddSingleton<IBackgroundJobClient>(services =>
    new BackgroundJobClient(services.GetRequiredService<JobStorage>()));
builder.Services.AddHostedService(services => new BackgroundJobServerHostedService(
    services.GetRequiredService<JobStorage>(),
    new BackgroundJobServerOptions
    {
        WorkerCount = 2,
        Activator = new AspNetCoreJobActivator(services.GetRequiredService<IServiceScopeFactory>())
    },
    [],
    services.GetRequiredService<IHostApplicationLifetime>()));
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => TypedResults.Ok(new { status = "ok" }));
app.MapPrivateBatches();
app.Run();

public partial class Program;
