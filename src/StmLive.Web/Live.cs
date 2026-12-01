using System.IO.Compression;
using Dapper;
using Microsoft.AspNetCore.SignalR;
using Npgsql;
using StmLive.Core;
using StmLive.Core.Realtime;

namespace StmLive.Web;

public sealed class VehicleHub : Hub;

public sealed record Snapshot(string Mode, long Ts, IReadOnlyList<VehicleDto> Vehicles, string? Note);

/// <summary>The last snapshot pushed to clients; /api/vehicles serves the same data.</summary>
public sealed class LiveSnapshot
{
    private volatile Snapshot _current = new("starting", 0, [], null);
    public Snapshot Current => _current;
    public void Set(Snapshot s) => _current = s;
}

/// <summary>
/// Pushes vehicles to every SignalR client. Live mode: wakes on the ingest worker's
/// <c>pg_notify('positions')</c>. When no position is newer than 5 minutes (feed down, key missing,
/// worker paused), it switches to replay mode and loops the recorded fixture so the demo still moves.
/// </summary>
public sealed class LiveBroadcaster(NpgsqlDataSource db, Queries queries, ReplayFeed replay, LiveSnapshot snap,
    IHubContext<VehicleHub> hub, TimeProvider clock, ILogger<LiveBroadcaster> logger) : BackgroundService
{
    private static readonly TimeSpan Stale = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RunAsync(ct); }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("Live loop error: {Message}; retrying", e.Message);
                await Task.Delay(TimeSpan.FromSeconds(5), clock, ct);
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var notified = 0;
        conn.Notification += (_, _) => Interlocked.Exchange(ref notified, 1);
        await conn.ExecuteAsync("listen positions");
        await PublishAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            // Wait up to 30 s for a notification; on timeout, re-check staleness (and advance replay).
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try { await conn.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            Interlocked.Exchange(ref notified, 0);
            await PublishAsync(ct);
        }
    }

    private async Task PublishAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var latest = await queries.LatestVehicleTsAsync();
        Snapshot s;
        if (latest is { } l && now - l < Stale)
            s = new Snapshot("live", now.ToUnixTimeSeconds(), await queries.VehiclesAsync(Stale), null);
        else if (replay.Available)
            s = new Snapshot("replay", now.ToUnixTimeSeconds(), await replay.NextAsync(now, ct),
                latest is null ? "No live data collected yet: showing a recorded slice of the STM feed."
                               : $"Live feed paused since {latest:yyyy-MM-dd HH:mm} UTC: showing a recorded slice of the STM feed.");
        else
            s = new Snapshot("offline", now.ToUnixTimeSeconds(), [], "Live feed unavailable.");
        snap.Set(s);
        await hub.Clients.All.SendAsync("snapshot", s, ct);
    }
}

/// <summary>
/// Recorded GTFS-realtime snapshots (fixtures/replay), played one per 30 s and looped.
/// Delays come from the paired trip-update snapshot against the active schedule, like the live path.
/// </summary>
public sealed class ReplayFeed
{
    private readonly NpgsqlDataSource _db;
    private readonly (string Vehicles, string? Trips)[] _frames;
    private int _i;

    public ReplayFeed(NpgsqlDataSource db, IConfiguration config, IHostEnvironment env)
    {
        _db = db;
        var dir = config["Replay:Dir"] ?? Path.Combine(env.ContentRootPath, "replay");
        if (!Directory.Exists(dir)) { _frames = []; return; }
        var trips = Directory.GetFiles(dir, "*_trips.pb.gz").ToDictionary(f => Path.GetFileName(f)[..16]);
        _frames = Directory.GetFiles(dir, "*_vehicles.pb.gz").Order(StringComparer.Ordinal)
            .Select(v => (v, trips.GetValueOrDefault(Path.GetFileName(v)[..16]))).ToArray();
    }

    public bool Available => _frames.Length > 0;

    public async Task<IReadOnlyList<VehicleDto>> NextAsync(DateTimeOffset now, CancellationToken ct)
    {
        var (vFile, tFile) = _frames[Interlocked.Increment(ref _i) % _frames.Length];
        var vehicles = FeedParser.Vehicles(FeedParser.Parse(Read(vFile)), now).Rows;
        var delays = tFile is null ? new Dictionary<string, int>() : await DelaysAsync(FeedParser.TripUpdates(FeedParser.Parse(Read(tFile)), now).Rows, ct);
        return vehicles.Select(v => new VehicleDto(v.VehicleId, v.Lat, v.Lon, v.Bearing, v.Speed, v.RouteId, v.TripId,
            v.TripId is { } t && delays.TryGetValue(t, out var d) ? d : null, now.ToUnixTimeSeconds(), v.Occupancy)).ToList();
    }

    /// <summary>Delay at each trip's next predicted stop: predicted - scheduled (active schedule).</summary>
    private async Task<Dictionary<string, int>> DelaysAsync(IReadOnlyList<StopPredictionRow> rows, CancellationToken ct)
    {
        var next = rows.Where(r => r.PredictedAt is not null).GroupBy(r => r.TripId).Select(g => g.MinBy(r => r.StopSequence)!).ToList();
        if (next.Count == 0) return new();
        try
        {
            await using var c = await _db.OpenConnectionAsync(ct);
            var res = await c.QueryAsync<(string TripId, int DelayS)>("""
                select x.trip_id, extract(epoch from x.predicted - (((x.start_date + time '12:00') at time zone 'America/Montreal')
                         - interval '12 hours' + make_interval(secs => st.arrival_s)))::int
                from unnest(@trips, @seqs, @dates, @preds) as x(trip_id, seq, start_date, predicted)
                join gtfs_feeds f on f.active
                join stop_times st on st.feed_id = f.feed_id and st.trip_id = x.trip_id and st.stop_sequence = x.seq
                """, new
            {
                trips = next.Select(r => r.TripId).ToArray(),
                seqs = next.Select(r => r.StopSequence).ToArray(),
                dates = next.Select(r => r.StartDate).ToArray(),
                preds = next.Select(r => r.PredictedAt!.Value.UtcDateTime).ToArray(),
            });
            return res.Where(r => Math.Abs(r.DelayS) < 3 * 3600).ToDictionary(r => r.TripId, r => r.DelayS);
        }
        catch (PostgresException) { return new(); } // no schedule loaded: buses still move, uncoloured
    }

    private static byte[] Read(string gz)
    {
        using var s = new GZipStream(File.OpenRead(gz), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
