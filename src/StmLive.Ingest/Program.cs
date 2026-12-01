using Npgsql;
using Prometheus;
using StmLive.Core;
using StmLive.Core.Db;
using StmLive.Core.Hosting;
using StmLive.Core.Gtfs;
using StmLive.Core.Prediction;
using StmLive.Core.Realtime;
using StmLive.Ingest;

if (args is ["inspect", var file]) return Inspect.Run(file);
if (args is ["fixture-trips", var dir]) return FixtureTrips.Run(dir);
if (args is ["healthcheck", ..]) return await Healthcheck.RunAsync(args.Length > 1 ? args[1] : "http://127.0.0.1:8081/health");

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true, reloadOnChange: false);
builder.WebHost.UseUrls(builder.Configuration["URLS"] ?? "http://0.0.0.0:8081");

var opt = builder.Configuration.GetStmOptions();
builder.Services.AddSingleton(opt);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => builder.Configuration.CreateDataSource("stm-live-ingest"));
builder.Services.AddSingleton<IngestState>();
builder.Services.AddSingleton<RealtimeStore>();
builder.Services.AddSingleton<Maintenance>();
builder.Services.AddSingleton<ModelTrainer>();
builder.Services.AddScoped<StaticLoader>();
builder.Services.AddHttpClient("static", c =>
{
    c.Timeout = TimeSpan.FromMinutes(10);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("stm-live/1.0 (+https://github.com/Mathuverse/stm-live)");
});
builder.Services.AddHttpClient<StmFeedSource>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(20);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("stm-live/1.0 (+https://github.com/Mathuverse/stm-live)");
});
builder.Services.AddSingleton<IFeedSource>(sp => opt.ReplayDir is { } dir
    ? new ReplayFeedSource(dir)
    : sp.GetRequiredService<StmFeedSource>());
builder.Services.AddHostedService<StartupMigration>();
builder.Services.AddSingleton<PollerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PollerService>());
builder.Services.AddHostedService<StaticRefreshService>();
builder.Services.AddHostedService<MaintenanceService>();

var app = builder.Build();
if (args is ["train"])
{
    // Manual run: `dotnet StmLive.Ingest.dll train` (same job the worker runs nightly).
    var result = await app.Services.GetRequiredService<ModelTrainer>().TrainAsync(DateTimeOffset.UtcNow);
    Console.WriteLine(result.Summary);
    return 0;
}

// 200 only when the worker is really doing its job: schema applied, schedule loaded, vehicles polled in the last 3 minutes.
app.MapGet("/health", (IngestState s, IFeedSource src, TimeProvider clock) =>
{
    var now = clock.GetUtcNow();
    var problems = new List<string>();
    if (!s.Migrated) problems.Add("migrations not applied");
    if (!s.HasActiveFeed) problems.Add("no GTFS static feed loaded");
    if (!src.Configured) problems.Add("no STM API key");
    else if (s.LastVehicles is null || now - s.LastVehicles > TimeSpan.FromMinutes(3)) problems.Add("no vehicle poll in the last 3 minutes");
    var body = new { status = problems.Count == 0 ? "ok" : "degraded", problems, lastVehicles = s.LastVehicles, lastTrips = s.LastTrips, lastStaticLoad = s.LastStaticLoad, lastError = s.LastError };
    return problems.Count == 0 ? Results.Ok(body) : Results.Json(body, statusCode: 503);
});
app.MapMetrics("/metrics");
app.Run();
return 0;

/// <summary>Applies migrations and creates today's partitions before any poller writes.</summary>
internal sealed class StartupMigration(NpgsqlDataSource db, Maintenance maintenance, IngestState state, TimeProvider clock, ILogger<StartupMigration> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Migrator.MigrateAsync(db, logger, ct);
                await maintenance.EnsurePartitionsAsync(clock.GetUtcNow(), ct: ct);
                state.Migrated = true;
                return;
            }
            catch (NpgsqlException e)
            {
                logger.LogWarning("Database not ready ({Message}); retrying in {Delay}", e.Message, delay);
                await Task.Delay(delay, ct);
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
        }
    }
}
