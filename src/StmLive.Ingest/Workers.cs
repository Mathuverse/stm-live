using Npgsql;
using Prometheus;
using StmLive.Core;
using StmLive.Core.Db;
using StmLive.Core.Gtfs;
using StmLive.Core.Prediction;
using StmLive.Core.Realtime;

namespace StmLive.Ingest;

/// <summary>Shared state for /health and the data-health panel.</summary>
public sealed class IngestState
{
    public volatile bool Migrated;
    public DateTimeOffset? LastVehicles;
    public DateTimeOffset? LastTrips;
    public DateTimeOffset? LastStaticLoad;
    public string? LastError;
    public bool HasActiveFeed;
}

public static class IngestMetrics
{
    public static readonly Counter Polls = Metrics.CreateCounter("stm_polls_total", "Feed polls by feed and outcome", "feed", "outcome");
    public static readonly Histogram PollSeconds = Metrics.CreateHistogram("stm_poll_duration_seconds", "Fetch + store time per poll", "feed");
    public static readonly Gauge Entities = Metrics.CreateGauge("stm_feed_entities", "Entities in the last successful poll", "feed");
    public static readonly Gauge LastSuccess = Metrics.CreateGauge("stm_last_success_unixtime", "Unix time of the last successful poll", "feed");
    public static readonly Counter Rows = Metrics.CreateCounter("stm_rows_written_total", "Rows written", "table");
}

/// <summary>Polls both feeds every PollSeconds, backs off on errors, and records gaps longer than 90 s.</summary>
public sealed class PollerService(IFeedSource source, RealtimeStore store, StmOptions opt, IngestState state, TimeProvider clock,
    ILogger<PollerService> logger) : BackgroundService
{
    private static readonly TimeSpan GapThreshold = TimeSpan.FromSeconds(90);
    private readonly Dictionary<string, DateTimeOffset> _lastOk = new();
    private readonly Dictionary<string, string?> _lastErr = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!state.Migrated && !ct.IsCancellationRequested) await Task.Delay(500, ct);
        if (!source.Configured)
        {
            state.LastError = "STM_API_KEY not configured: not polling";
            logger.LogWarning("{Error}", state.LastError);
            return;
        }
        var interval = TimeSpan.FromSeconds(opt.PollSeconds);
        var backoff = TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            var started = clock.GetUtcNow();
            TimeSpan? retryAfter = null;
            var ok = true;
            foreach (var feed in new[] { "vehicles", "trips" })
            {
                var r = await PollOnceAsync(feed, ct);
                ok &= r.ok;
                if (r.retryAfter is { } ra && (retryAfter is null || ra > retryAfter)) retryAfter = ra;
            }
            backoff = ok ? TimeSpan.Zero : Next(backoff);
            var wait = interval - (clock.GetUtcNow() - started);
            if (backoff > wait) wait = backoff;
            if (retryAfter is { } r2 && r2 > wait) wait = r2;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, clock, ct);
        }
    }

    private static TimeSpan Next(TimeSpan b) => b == TimeSpan.Zero ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(Math.Min(300, b.TotalSeconds * 2));

    public async Task<(bool ok, TimeSpan? retryAfter)> PollOnceAsync(string feed, CancellationToken ct)
    {
        var started = clock.GetUtcNow();
        using var timer = IngestMetrics.PollSeconds.WithLabels(feed).NewTimer();
        var fetch = await source.FetchAsync(feed, ct);
        DateTimeOffset? header = null;
        int? entities = null;
        string? error = fetch.Error;
        if (fetch.Body is { } body)
        {
            try
            {
                var msg = FeedParser.Parse(body);
                var now = clock.GetUtcNow();
                if (feed == "vehicles")
                {
                    var parsed = FeedParser.Vehicles(msg, now);
                    header = parsed.HeaderTs; entities = parsed.Entities;
                    var pollId = await store.LogPollAsync(feed, started, header, fetch.Status, entities, body.Length,
                        (int)(clock.GetUtcNow() - started).TotalMilliseconds, null, ct);
                    var n = await store.WriteVehiclesAsync(pollId, parsed.Rows, ct);
                    IngestMetrics.Rows.WithLabels("vehicle_positions").Inc(n);
                    state.LastVehicles = now;
                }
                else
                {
                    var parsed = FeedParser.TripUpdates(msg, now);
                    header = parsed.HeaderTs; entities = parsed.Entities;
                    await store.LogPollAsync(feed, started, header, fetch.Status, entities, body.Length,
                        (int)(clock.GetUtcNow() - started).TotalMilliseconds, null, ct);
                    if (state.HasActiveFeed)
                    {
                        var res = await store.WriteTripUpdatesAsync(parsed.Rows, now, ct);
                        IngestMetrics.Rows.WithLabels("stop_delays").Inc(res.Finalized);
                    }
                    state.LastTrips = now;
                }
                IngestMetrics.Entities.WithLabels(feed).Set(entities ?? 0);
                IngestMetrics.LastSuccess.WithLabels(feed).Set(now.ToUnixTimeSeconds());
                IngestMetrics.Polls.WithLabels(feed, "ok").Inc();
                await CloseGapAsync(feed, now, ct);
                _lastErr[feed] = null;
                return (true, null);
            }
            catch (Exception e) when (e is Google.Protobuf.InvalidProtocolBufferException or NpgsqlException or InvalidOperationException)
            {
                error = $"{e.GetType().Name}: {e.Message}";
            }
        }
        IngestMetrics.Polls.WithLabels(feed, "error").Inc();
        _lastErr[feed] = error;
        state.LastError = $"{feed}: {error}";
        logger.LogWarning("Poll {Feed} failed: {Error}", feed, error);
        try
        {
            await store.LogPollAsync(feed, started, header, fetch.Status, entities, fetch.Body?.Length,
                (int)(clock.GetUtcNow() - started).TotalMilliseconds, error, ct);
        }
        catch (NpgsqlException) { /* database down: nothing to log into */ }
        return (false, fetch.RetryAfter);
    }

    /// <summary>On success after more than 90 s without one, record the outage window in feed_gaps.</summary>
    private async Task CloseGapAsync(string feed, DateTimeOffset now, CancellationToken ct)
    {
        if (_lastOk.TryGetValue(feed, out var prev) && now - prev > GapThreshold)
        {
            await store.LogGapAsync(feed, prev, now, _lastErr.GetValueOrDefault(feed) ?? "no successful poll", ct);
            logger.LogWarning("Feed {Feed} gap {From:u} to {To:u}", feed, prev, now);
        }
        _lastOk[feed] = now;
    }
}

/// <summary>Loads GTFS static at startup when none is active, then checks daily at 04:15 Montréal time.</summary>
public sealed class StaticRefreshService(IServiceProvider sp, StmOptions opt, IngestState state, NpgsqlDataSource db, TimeProvider clock,
    IHttpClientFactory httpFactory, ILogger<StaticRefreshService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!state.Migrated && !ct.IsCancellationRequested) await Task.Delay(500, ct);
        await using (var cmd = db.CreateCommand("select exists (select 1 from gtfs_feeds where active)"))
            state.HasActiveFeed = (bool)(await cmd.ExecuteScalarAsync(ct))!;
        if (!state.HasActiveFeed) await RefreshAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            var local = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), GtfsTime.Montreal);
            var next = new DateTimeOffset(local.Date.AddHours(4).AddMinutes(15), local.Offset);
            if (next <= local) next = next.AddDays(1);
            await Task.Delay(next - local, clock, ct);
            await RefreshAsync(ct);
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(opt.DataDir);
            var zip = Path.Combine(opt.DataDir, "gtfs_stm.zip");
            var http = httpFactory.CreateClient("static");
            using var res = await http.GetAsync(opt.StaticUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            res.EnsureSuccessStatusCode();
            await using (var f = File.Create(zip)) await res.Content.CopyToAsync(f, ct);
            var lastModified = res.Content.Headers.LastModified?.ToString("R");
            using var scope = sp.CreateScope();
            var loader = scope.ServiceProvider.GetRequiredService<StaticLoader>();
            var result = await loader.LoadAsync(zip, lastModified, ct);
            state.HasActiveFeed = true;
            state.LastStaticLoad = clock.GetUtcNow();
            File.Delete(zip);
            logger.LogInformation("GTFS static check done: feed {FeedId}, new={Loaded}", result.FeedId, result.Loaded);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or NpgsqlException or InvalidDataException)
        {
            state.LastError = $"static: {e.Message}";
            logger.LogError(e, "GTFS static refresh failed; retrying next day (or at restart)");
        }
    }
}

/// <summary>Every 10 minutes: partitions ahead, retention, hourly aggregates. Once a night (after 03:30 Montréal): model training.</summary>
public sealed class MaintenanceService(Maintenance maintenance, ModelTrainer trainer, IngestState state, TimeProvider clock, ILogger<MaintenanceService> logger) : BackgroundService
{
    private DateOnly _trainedOn;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!state.Migrated && !ct.IsCancellationRequested) await Task.Delay(500, ct);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10), clock);
        do
        {
            try
            {
                var now = clock.GetUtcNow();
                await maintenance.EnsurePartitionsAsync(now, ct: ct);
                await maintenance.ApplyRetentionAsync(now, new RetentionOptions(), ct);
                await maintenance.AggregateAsync(now, ct);
                var local = TimeZoneInfo.ConvertTime(now, GtfsTime.Montreal);
                if (local.Hour == 3 && local.Minute >= 30 && _trainedOn != DateOnly.FromDateTime(local.DateTime))
                {
                    _trainedOn = DateOnly.FromDateTime(local.DateTime);
                    await trainer.TrainAsync(now, ct); // skips itself until there are 14 days of history
                }
            }
            catch (NpgsqlException e) { logger.LogError(e, "Maintenance failed"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
