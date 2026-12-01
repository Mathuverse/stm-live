using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Npgsql;
using StmLive.Core;
using StmLive.Core.Db;
using StmLive.Core.Hosting;
using StmLive.Core.Prediction;
using StmLive.Web;

if (args is ["healthcheck", ..]) return await Healthcheck.RunAsync(args.Length > 1 ? args[1] : "http://127.0.0.1:8080/health");

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true, reloadOnChange: false);
builder.WebHost.UseUrls(builder.Configuration["URLS"] ?? "http://0.0.0.0:8080");
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 16 * 1024); // read-only API: tiny bodies only

var portfolio = builder.Configuration["Portfolio:Origin"] ?? "https://mathuverse.dev";
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => builder.Configuration.CreateDataSource("stm-live-web"));
builder.Services.AddSingleton<Queries>();
builder.Services.AddSingleton<LiveSnapshot>();
builder.Services.AddSingleton<ReplayFeed>();
builder.Services.AddSingleton<DelayPredictor>();
builder.Services.AddSingleton<WebState>();
builder.Services.AddHostedService<WebStartup>();
builder.Services.AddHostedService<LiveBroadcaster>();
builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 4 * 1024);
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(portfolio).WithMethods("GET").AllowAnyHeader()));
builder.Services.AddProblemDetails();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Behind Cloudflare -> Traefik, the client IP arrives in CF-Connecting-IP.
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        if (ctx.Request.Path.StartsWithSegments("/health")) return RateLimitPartition.GetNoLimiter("health");
        var ip = ctx.Request.Headers["CF-Connecting-IP"].FirstOrDefault() ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
        });
    });
});

var app = builder.Build();
app.UseExceptionHandler();
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    h["Permissions-Policy"] = "geolocation=(), camera=(), microphone=()";
    h["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
        "font-src 'self' https://fonts.gstatic.com; img-src 'self' data: blob: https://tiles.openfreemap.org; " +
        "connect-src 'self' https://tiles.openfreemap.org https://protomaps.github.io; worker-src 'self' blob:; child-src blob:; " +
        $"frame-ancestors 'self' {portfolio}; base-uri 'self'; form-action 'self'";
    await next();
});
app.UseRateLimiter();
app.UseCors();

app.UseDefaultFiles();
var types = new FileExtensionContentTypeProvider();
types.Mappings[".pmtiles"] = "application/octet-stream";
app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = types });
var tiles = builder.Configuration["Tiles:Path"] ?? "/data/tiles/montreal.pmtiles";
if (File.Exists(tiles))
    app.MapGet("/tiles/montreal.pmtiles", () => Results.File(tiles, "application/octet-stream", enableRangeProcessing: true));

// 200 only when the app can really serve: database reachable and schema current. The portfolio's wake-up polling relies on it.
app.MapGet("/health", async (WebState s, NpgsqlDataSource db) =>
    s.Ready && await Migrator.IsUpToDateAsync(db) ? Results.Ok(new { status = "ok" }) : Results.Json(new { status = "starting" }, statusCode: 503));

var api = app.MapGroup("/api");
api.MapGet("/config", () => new { tiles = File.Exists(tiles) ? "pmtiles" : "openfreemap", attribution = "© STM (CC BY 4.0)" });
api.MapGet("/routes", (Queries q) => q.RoutesAsync());
api.MapGet("/routes/{routeId}/stops", async (string routeId, Queries q) => Valid.Id(routeId) ? Results.Ok(await q.RouteStopsAsync(routeId)) : Results.BadRequest());
api.MapGet("/vehicles", (LiveSnapshot s) => s.Current);
api.MapGet("/trips/{tripId}", async (string tripId, Queries q) =>
    !Valid.Id(tripId) ? Results.BadRequest() : await q.TripAsync(tripId) is { } t ? Results.Ok(t) : Results.NotFound());
api.MapGet("/heatmap", async (DateOnly? from, DateOnly? to, string? route, string? days, Queries q, TimeProvider clock) =>
{
    if (!Valid.Range(from, to, clock, 400, out var f, out var t) || route is not null && !Valid.Id(route)) return Results.BadRequest();
    var dayType = days is "weekday" or "saturday" or "sunday" ? days : "all";
    return Results.Ok(await q.HeatmapAsync(f, t, route, dayType));
});
api.MapGet("/stops/heat", async (DateOnly? from, DateOnly? to, string? route, Queries q, TimeProvider clock) =>
{
    if (!Valid.Range(from, to, clock, 90, out var f, out var t) || route is not null && !Valid.Id(route)) return Results.BadRequest();
    return Results.Ok(await q.StopHeatAsync(f, t, route));
});
api.MapGet("/predict", async (string route, string stop, DateOnly date, TimeOnly time, DelayPredictor p) =>
    !Valid.Id(route) || !Valid.Id(stop) ? Results.BadRequest() : Results.Ok(await p.PredictAsync(route, stop, date, time)));
api.MapGet("/evaluation", (DelayPredictor p) => p.EvaluationAsync());
api.MapGet("/data-health", (Queries q) => q.DataHealthAsync());
app.MapHub<VehicleHub>("/hubs/vehicles");
app.MapFallbackToFile("index.html");
app.Run();
return 0;

namespace StmLive.Web
{
    public sealed class WebState { public volatile bool Ready; }

    /// <summary>Applies migrations (shared advisory lock with the ingest worker), then marks the app ready.</summary>
    internal sealed class WebStartup(NpgsqlDataSource db, WebState state, ILogger<WebStartup> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            var delay = TimeSpan.FromSeconds(1);
            while (!ct.IsCancellationRequested)
            {
                try { await Migrator.MigrateAsync(db, logger, ct); state.Ready = true; return; }
                catch (NpgsqlException e)
                {
                    logger.LogWarning("Database not ready ({Message})", e.Message);
                    await Task.Delay(delay, ct);
                    delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
                }
            }
        }
    }

    internal static class Valid
    {
        /// <summary>GTFS ids here are short alphanumeric strings; anything else is rejected before it reaches SQL.</summary>
        public static bool Id(string s) => s.Length is > 0 and <= 40 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

        public static bool Range(DateOnly? from, DateOnly? to, TimeProvider clock, int maxDays, out DateOnly f, out DateOnly t)
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), StmLive.Core.Gtfs.GtfsTime.Montreal).DateTime);
            t = to ?? today;
            f = from ?? t.AddDays(-27);
            return f <= t && t.DayNumber - f.DayNumber < maxDays;
        }
    }
}
