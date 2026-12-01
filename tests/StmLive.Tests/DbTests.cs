using System.IO.Compression;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Images;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using StmLive.Core.Db;
using StmLive.Core.Gtfs;
using StmLive.Core.Realtime;
using Testcontainers.PostgreSql;

namespace StmLive.Tests;

/// <summary>One PostGIS container for the run; each test gets its own fresh, migrated database.</summary>
public sealed class PostgisFixture : IAsyncLifetime
{
    private IFutureDockerImage? _image;
    private PostgreSqlContainer? _pg;
    private int _n;

    public async Task InitializeAsync()
    {
        _image = new ImageFromDockerfileBuilder()
            .WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), "docker/postgis")
            .WithDockerfile("Dockerfile")
            .WithName("stm-live-postgis-test:17")
            .WithCleanUp(false)
            .Build();
        await _image.CreateAsync();
        _pg = new PostgreSqlBuilder(_image.FullName).WithDatabase("postgres").WithUsername("postgres").WithPassword("postgres").Build();
        await _pg.StartAsync();
    }

    public async Task<NpgsqlDataSource> NewDatabaseAsync()
    {
        var name = $"t{Interlocked.Increment(ref _n)}_{Guid.NewGuid():N}"[..20];
        await using (var admin = NpgsqlDataSource.Create(_pg!.GetConnectionString()))
        await using (var cmd = admin.CreateCommand($"create database {name}"))
            await cmd.ExecuteNonQueryAsync();
        var cs = new NpgsqlConnectionStringBuilder(_pg.GetConnectionString()) { Database = name }.ConnectionString;
        var db = NpgsqlDataSource.Create(cs);
        await Migrator.MigrateAsync(db, NullLogger.Instance);
        return db;
    }

    public async Task DisposeAsync()
    {
        if (_pg is not null) await _pg.DisposeAsync();
    }
}

[CollectionDefinition("db")]
public sealed class DbCollection : ICollectionFixture<PostgisFixture>;

[Collection("db")]
public sealed class DelayMatchingTests(PostgisFixture fx)
{
    private static readonly DateOnly Day = new(2026, 11, 30); // EST, UTC-5
    private static DateTimeOffset Local(int h, int m, int s = 0) => new(2026, 11, 30, h, m, s, TimeSpan.FromHours(-5));

    [Fact]
    public async Task Stops_are_finalized_when_passed_and_when_the_trip_ends()
    {
        await using var db = await fx.NewDatabaseAsync();
        await LoadAsync(db, SyntheticGtfs.Zip());
        var maint = new Maintenance(db, NullLogger<Maintenance>.Instance);
        await maint.EnsurePartitionsAsync(Local(8, 0));
        var store = new RealtimeStore(db);

        StopPredictionRow P(int seq, DateTimeOffset at) => new("T1", Day, seq, $"S{seq}", "999", at, null);

        await store.WriteTripUpdatesAsync([P(1, Local(8, 2)), P(2, Local(8, 7)), P(3, Local(8, 12))], Local(8, 1));
        (await Delays(db)).ShouldBeEmpty();

        // Stop 1 drops out of the update: the bus passed it, 2 min late.
        var r = await store.WriteTripUpdatesAsync([P(2, Local(8, 7, 30)), P(3, Local(8, 12, 30))], Local(8, 3));
        r.Finalized.ShouldBe(1);

        await store.WriteTripUpdatesAsync([P(3, Local(8, 13))], Local(8, 9));
        // A different trip keeps the feed non-empty while T1 disappears.
        await store.WriteTripUpdatesAsync([new("OTHER", Day, 1, null, null, Local(9, 0), null)], Local(8, 10));
        (await Delays(db)).Count.ShouldBe(2); // T1 missing only 1 min: not finalized yet
        await store.WriteTripUpdatesAsync([new("OTHER", Day, 1, null, null, Local(9, 0), null)], Local(8, 16));

        var delays = await Delays(db);
        delays.ShouldBe([(1, 120), (2, 150), (3, 180)]);
    }

    [Fact]
    public async Task Future_predictions_of_a_vanished_trip_are_dropped_not_recorded()
    {
        await using var db = await fx.NewDatabaseAsync();
        await LoadAsync(db, SyntheticGtfs.Zip());
        await new Maintenance(db, NullLogger<Maintenance>.Instance).EnsurePartitionsAsync(Local(8, 0));
        var store = new RealtimeStore(db);
        await store.WriteTripUpdatesAsync([new("T1", Day, 3, "S3", "999", Local(8, 30), null)], Local(8, 1));
        await store.WriteTripUpdatesAsync([new("OTHER", Day, 1, null, null, Local(9, 0), null)], Local(8, 5)); // T1 gone (cancelled mid-route)
        (await Delays(db)).ShouldBeEmpty();
    }

    private static async Task LoadAsync(NpgsqlDataSource db, string zip) =>
        (await new StaticLoader(db, NullLogger<StaticLoader>.Instance).LoadAsync(zip, null, CancellationToken.None, Day)).Loaded.ShouldBeTrue();

    private static async Task<List<(int seq, int delay)>> Delays(NpgsqlDataSource db)
    {
        var list = new List<(int, int)>();
        await using var cmd = db.CreateCommand("select stop_sequence, delay_s from stop_delays where trip_id = 'T1' order by stop_sequence");
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add((r.GetInt32(0), r.GetInt32(1)));
        return list;
    }
}

[Collection("db")]
public sealed class ReplayTests(PostgisFixture fx)
{
    [Fact]
    public async Task Recorded_feed_produces_plausible_delays_and_deduplicates_positions()
    {
        await using var db = await fx.NewDatabaseAsync();
        var load = await new StaticLoader(db, NullLogger<StaticLoader>.Instance).LoadAsync(Fixtures.GtfsZip, null, CancellationToken.None, Fixtures.RecordedOn);
        load.StopTimes.ShouldBeGreaterThan(1000);
        // Same file again: recognized by hash, nothing reloaded.
        (await new StaticLoader(db, NullLogger<StaticLoader>.Instance).LoadAsync(Fixtures.GtfsZip, null, CancellationToken.None, Fixtures.RecordedOn)).Loaded.ShouldBeFalse();

        var maint = new Maintenance(db, NullLogger<Maintenance>.Instance);
        var store = new RealtimeStore(db);
        var vehicles = Fixtures.Replay("vehicles");
        var trips = Fixtures.Replay("trips");
        DateTimeOffset last = default;
        for (var i = 0; i < trips.Length; i++)
        {
            var vMsg = FeedParser.Parse(Fixtures.Bytes(vehicles[i]));
            var tMsg = FeedParser.Parse(Fixtures.Bytes(trips[i]));
            var now = DateTimeOffset.FromUnixTimeSeconds((long)tMsg.Header.Timestamp);
            if (i == 0) await maint.EnsurePartitionsAsync(now);
            var v = FeedParser.Vehicles(vMsg, now);
            var poll = await store.LogPollAsync("vehicles", now, v.HeaderTs, 200, v.Entities, 0, 0, null, default);
            var inserted = await store.WriteVehiclesAsync(poll, v.Rows, default);
            if (i == 0) inserted.ShouldBe(v.Rows.Select(r => r.VehicleId).Distinct().Count());
            if (i == 0) (await store.WriteVehiclesAsync(poll, v.Rows, default)).ShouldBe(0); // same snapshot twice: no duplicates
            await store.WriteTripUpdatesAsync(FeedParser.TripUpdates(tMsg, now).Rows, now, default);
            last = now;
        }

        await using var cmd = db.CreateCommand("""
            select count(*)::int, percentile_cont(0.5) within group (order by delay_s),
                   0
            from stop_delays
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        var n = r.GetInt32(0);
        n.ShouldBeGreaterThan(100);                 // 9 minutes of a whole network passes hundreds of stops
        r.GetDouble(1).ShouldBeInRange(-120, 600);  // median delay of a working bus network
        await r.CloseAsync();

        // Every live bus with a trip in the schedule gets a delay for the map.
        await using var v2 = db.CreateCommand("select count(*)::int, count(delay_s)::int from vehicle_latest");
        await using var r2 = await v2.ExecuteReaderAsync();
        await r2.ReadAsync();
        r2.GetInt32(1).ShouldBeGreaterThan(r2.GetInt32(0) / 2);
    }
}

[Collection("db")]
public sealed class MaintenanceTests(PostgisFixture fx)
{
    [Fact]
    public async Task Retention_drops_expired_partitions_and_aggregation_builds_histograms()
    {
        await using var db = await fx.NewDatabaseAsync();
        var m = new Maintenance(db, NullLogger<Maintenance>.Instance);
        var old = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        await m.EnsurePartitionsAsync(old);
        await using (var cmd = db.CreateCommand("""
            insert into stop_delays (scheduled_at, trip_id, start_date, route_id, stop_id, stop_sequence, delay_s)
            select '2026-08-01 12:10+00'::timestamptz, 'T', '2026-08-01', 'R', 'S', g, d
            from (values (1, -400), (2, 0), (3, 30), (4, 2000)) v(g, d)
            """))
            await cmd.ExecuteNonQueryAsync();

        (await m.AggregateAsync(old.AddHours(4))).ShouldBe(1);
        await using (var cmd = db.CreateCommand("select n, hist from route_hourly"))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            await r.ReadAsync();
            r.GetInt32(0).ShouldBe(4);
            var hist = r.GetFieldValue<int[]>(1);
            hist.Length.ShouldBe(37);
            hist[0].ShouldBe(1); hist[6].ShouldBe(2); hist[36].ShouldBe(1);
        }
        (await m.AggregateAsync(old.AddHours(4))).ShouldBe(0); // already done

        var health = await new StmLive.Core.Queries(db).DataHealthAsync(); // every column maps (regression: int vs long)
        health.PerHour.Count.ShouldBe(48);
        health.DelayRows.ShouldBe(4);

        var dropped = await m.ApplyRetentionAsync(old.AddDays(20), new RetentionOptions());
        dropped.ShouldContain("stop_delays_20260801");
        await using var c2 = db.CreateCommand("select count(*)::int from route_hourly");
        ((int)(await c2.ExecuteScalarAsync())!).ShouldBe(1); // aggregates are kept forever
    }
}

/// <summary>One bus route, one trip, three stops at 08:00, 08:05, 08:10 on Nov 30 2026.</summary>
internal static class SyntheticGtfs
{
    public static string Zip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gtfs-synthetic-{Guid.NewGuid():N}.zip");
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, string body)
        {
            using var w = new StreamWriter(z.CreateEntry(name).Open(), new UTF8Encoding(false));
            w.Write(body);
        }
        Add("routes.txt", "route_id,route_short_name,route_long_name,route_type\n999,999,Test,3\n");
        Add("stops.txt", "stop_id,stop_name,stop_lat,stop_lon\nS1,One,45.5,-73.6\nS2,Two,45.51,-73.6\nS3,Three,45.52,-73.6\n");
        Add("trips.txt", "route_id,service_id,trip_id,shape_id\n999,WK,T1,SH\n");
        Add("stop_times.txt", "trip_id,arrival_time,departure_time,stop_id,stop_sequence\nT1,08:00:00,08:00:00,S1,1\nT1,08:05:00,08:05:00,S2,2\nT1,08:10:00,08:10:00,S3,3\n");
        Add("shapes.txt", "shape_id,shape_pt_lat,shape_pt_lon,shape_pt_sequence\nSH,45.5,-73.6,1\nSH,45.52,-73.6,2\n");
        Add("calendar.txt", "service_id,monday,tuesday,wednesday,thursday,friday,saturday,sunday,start_date,end_date\nWK,1,1,1,1,1,0,0,20261101,20991231\n");
        return path;
    }
}
