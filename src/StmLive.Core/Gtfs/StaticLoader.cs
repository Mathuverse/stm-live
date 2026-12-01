using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace StmLive.Core.Gtfs;

public sealed record StaticLoadResult(int FeedId, bool Loaded, string Sha256, long StopTimes, long Trips);

/// <summary>
/// Loads a GTFS zip into a new feed version and switches it active in one transaction.
/// Buses only (route_type 3): STM's realtime feed covers buses, and its terms say metro
/// timetables are indicative and not for building metro schedule apps.
/// </summary>
public sealed class StaticLoader(NpgsqlDataSource db, ILogger<StaticLoader> logger)
{
    public const int BusRouteType = 3;

    /// <param name="serviceFrom">Trips whose service has ended before this date are skipped (default: yesterday, Montréal).
    /// STM zips carry past schedule periods; skipping them saves about a third of stop_times.</param>
    public async Task<StaticLoadResult> LoadAsync(string zipPath, string? lastModified, CancellationToken ct, DateOnly? serviceFrom = null)
    {
        var from = serviceFrom ?? GtfsTime.LocalDate(DateTimeOffset.UtcNow).AddDays(-1);
        var sha = await Sha256Async(zipPath, ct);
        await using (var check = db.CreateCommand("select feed_id from gtfs_feeds where sha256 = @s and active"))
        {
            check.Parameters.AddWithValue("s", sha);
            if (await check.ExecuteScalarAsync(ct) is int existing)
            {
                logger.LogInformation("GTFS static unchanged (feed {FeedId})", existing);
                return new StaticLoadResult(existing, false, sha, 0, 0);
            }
        }

        using var zip = ZipFile.OpenRead(zipPath);
        Stream Open(string name) => (zip.GetEntry(name) ?? throw new InvalidDataException($"{name} missing from GTFS zip")).Open();

        await using var conn = await db.OpenConnectionAsync(ct);
        // A failed earlier load of the same file leaves an inactive row behind: clear it first.
        await DropInactiveFeedsAsync(conn, sha, ct);

        int feedId;
        string? feedVersion = null; DateOnly? start = null, end = null;
        if (zip.GetEntry("feed_info.txt") is not null)
        {
            using var csv = new CsvReader(Open("feed_info.txt"));
            if (csv.Read())
            {
                feedVersion = csv.Optional(csv.ColumnOrMinusOne("feed_version"));
                var s = csv.Optional(csv.ColumnOrMinusOne("feed_start_date"));
                var e = csv.Optional(csv.ColumnOrMinusOne("feed_end_date"));
                if (s is not null) start = GtfsTime.ParseDate(s);
                if (e is not null) end = GtfsTime.ParseDate(e);
            }
        }
        await using (var cmd = new NpgsqlCommand(
            "insert into gtfs_feeds (sha256, last_modified, feed_version, start_date, end_date) values (@s, @lm, @v, @sd, @ed) returning feed_id", conn))
        {
            cmd.Parameters.AddWithValue("s", sha);
            cmd.Parameters.AddWithValue("lm", (object?)lastModified ?? DBNull.Value);
            cmd.Parameters.AddWithValue("v", (object?)feedVersion ?? DBNull.Value);
            cmd.Parameters.Add(new NpgsqlParameter("sd", NpgsqlDbType.Date) { Value = (object?)start ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("ed", NpgsqlDbType.Date) { Value = (object?)end ?? DBNull.Value });
            feedId = (int)(await cmd.ExecuteScalarAsync(ct))!;
        }
        logger.LogInformation("Loading GTFS static as feed {FeedId} (version {Version})", feedId, feedVersion);

        var busRoutes = await LoadRoutesAsync(conn, feedId, Open("routes.txt"), ct);
        await LoadStopsAsync(conn, feedId, Open("stops.txt"), ct);
        var calendarEnds = await LoadCalendarAsync(conn, feedId, zip.GetEntry("calendar.txt") is null ? null : Open("calendar.txt"), ct);
        var addedDates = await LoadCalendarDatesAsync(conn, feedId, zip.GetEntry("calendar_dates.txt") is null ? null : Open("calendar_dates.txt"), from, ct);
        bool Running(string service) => calendarEnds is null
            || calendarEnds.TryGetValue(service, out var end) && end >= from
            || addedDates.Contains(service);
        var busTrips = await LoadTripsAsync(conn, feedId, Open("trips.txt"), busRoutes, Running, ct);
        await LoadShapesAsync(conn, feedId, Open("shapes.txt"), ct);
        var stopTimes = await LoadStopTimesAsync(conn, feedId, Open("stop_times.txt"), busTrips, ct);

        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await Exec(conn, "update gtfs_feeds set active = false where active", ct, tx);
            await Exec(conn, $"update gtfs_feeds set active = true where feed_id = {feedId}", ct, tx);
            await tx.CommitAsync(ct);
        }
        await DropInactiveFeedsAsync(conn, null, ct);
        await Exec(conn, "analyze routes; analyze stops; analyze trips; analyze shapes;", ct);
        logger.LogInformation("GTFS feed {FeedId} active: {Trips} bus trips, {StopTimes} stop times", feedId, busTrips.Count, stopTimes);
        return new StaticLoadResult(feedId, true, sha, stopTimes, busTrips.Count);
    }

    private static async Task<HashSet<string>> LoadRoutesAsync(NpgsqlConnection conn, int feedId, Stream s, CancellationToken ct)
    {
        var bus = new HashSet<string>(StringComparer.Ordinal);
        using var csv = new CsvReader(s);
        int id = csv.Column("route_id"), sn = csv.ColumnOrMinusOne("route_short_name"), ln = csv.ColumnOrMinusOne("route_long_name"),
            type = csv.Column("route_type"), color = csv.ColumnOrMinusOne("route_color"), tcolor = csv.ColumnOrMinusOne("route_text_color");
        await using var w = await conn.BeginBinaryImportAsync("copy routes (feed_id, route_id, short_name, long_name, route_type, color, text_color) from stdin (format binary)", ct);
        while (csv.Read())
        {
            var rt = int.Parse(csv[type]);
            if (rt == BusRouteType) bus.Add(csv[id]);
            await w.StartRowAsync(ct);
            await w.WriteAsync(feedId, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(csv[id], NpgsqlDbType.Text, ct);
            await WriteText(w, csv.Optional(sn), ct);
            await WriteText(w, csv.Optional(ln), ct);
            await w.WriteAsync(rt, NpgsqlDbType.Integer, ct);
            await WriteText(w, csv.Optional(color), ct);
            await WriteText(w, csv.Optional(tcolor), ct);
        }
        await w.CompleteAsync(ct);
        return bus;
    }

    private static async Task LoadStopsAsync(NpgsqlConnection conn, int feedId, Stream s, CancellationToken ct)
    {
        await Exec(conn, "create temp table tmp_stops (stop_id text, code text, name text, lat float8, lon float8, location_type smallint, parent text) on commit preserve rows", ct);
        using (var csv = new CsvReader(s))
        {
            int id = csv.Column("stop_id"), code = csv.ColumnOrMinusOne("stop_code"), name = csv.Column("stop_name"), lat = csv.Column("stop_lat"),
                lon = csv.Column("stop_lon"), lt = csv.ColumnOrMinusOne("location_type"), parent = csv.ColumnOrMinusOne("parent_station");
            await using var w = await conn.BeginBinaryImportAsync("copy tmp_stops from stdin (format binary)", ct);
            while (csv.Read())
            {
                if (csv.Optional(lat) is null || csv.Optional(lon) is null) continue;
                await w.StartRowAsync(ct);
                await w.WriteAsync(csv[id], NpgsqlDbType.Text, ct);
                await WriteText(w, csv.Optional(code), ct);
                await w.WriteAsync(csv[name], NpgsqlDbType.Text, ct);
                await w.WriteAsync(double.Parse(csv[lat], System.Globalization.CultureInfo.InvariantCulture), NpgsqlDbType.Double, ct);
                await w.WriteAsync(double.Parse(csv[lon], System.Globalization.CultureInfo.InvariantCulture), NpgsqlDbType.Double, ct);
                await w.WriteAsync((short)(csv.Optional(lt) is { } l ? short.Parse(l) : 0), NpgsqlDbType.Smallint, ct);
                await WriteText(w, csv.Optional(parent), ct);
            }
            await w.CompleteAsync(ct);
        }
        await Exec(conn, $"""
            insert into stops (feed_id, stop_id, code, name, geom, location_type, parent_station)
            select {feedId}, stop_id, code, name, st_setsrid(st_makepoint(lon, lat), 4326)::geography, location_type, parent from tmp_stops;
            drop table tmp_stops;
            """, ct);
    }

    private static async Task<HashSet<string>> LoadTripsAsync(NpgsqlConnection conn, int feedId, Stream s, HashSet<string> busRoutes, Func<string, bool> running, CancellationToken ct)
    {
        var trips = new HashSet<string>(StringComparer.Ordinal);
        using var csv = new CsvReader(s);
        int route = csv.Column("route_id"), service = csv.Column("service_id"), trip = csv.Column("trip_id"), head = csv.ColumnOrMinusOne("trip_headsign"),
            dir = csv.ColumnOrMinusOne("direction_id"), shape = csv.ColumnOrMinusOne("shape_id");
        await using var w = await conn.BeginBinaryImportAsync("copy trips (feed_id, trip_id, route_id, service_id, headsign, direction_id, shape_id) from stdin (format binary)", ct);
        while (csv.Read())
        {
            if (!busRoutes.Contains(csv[route]) || !running(csv[service])) continue;
            trips.Add(csv[trip]);
            await w.StartRowAsync(ct);
            await w.WriteAsync(feedId, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(csv[trip], NpgsqlDbType.Text, ct);
            await w.WriteAsync(csv[route], NpgsqlDbType.Text, ct);
            await w.WriteAsync(csv[service], NpgsqlDbType.Text, ct);
            await WriteText(w, csv.Optional(head), ct);
            if (csv.Optional(dir) is { } d) await w.WriteAsync(short.Parse(d), NpgsqlDbType.Smallint, ct); else await w.WriteNullAsync(ct);
            await WriteText(w, csv.Optional(shape), ct);
        }
        await w.CompleteAsync(ct);
        return trips;
    }

    private static async Task LoadShapesAsync(NpgsqlConnection conn, int feedId, Stream s, CancellationToken ct)
    {
        await Exec(conn, "create temp table tmp_shape_pts (shape_id text, seq int, lat float8, lon float8) on commit preserve rows", ct);
        using (var csv = new CsvReader(s))
        {
            int id = csv.Column("shape_id"), lat = csv.Column("shape_pt_lat"), lon = csv.Column("shape_pt_lon"), seq = csv.Column("shape_pt_sequence");
            await using var w = await conn.BeginBinaryImportAsync("copy tmp_shape_pts from stdin (format binary)", ct);
            while (csv.Read())
            {
                await w.StartRowAsync(ct);
                await w.WriteAsync(csv[id], NpgsqlDbType.Text, ct);
                await w.WriteAsync(int.Parse(csv[seq]), NpgsqlDbType.Integer, ct);
                await w.WriteAsync(double.Parse(csv[lat], System.Globalization.CultureInfo.InvariantCulture), NpgsqlDbType.Double, ct);
                await w.WriteAsync(double.Parse(csv[lon], System.Globalization.CultureInfo.InvariantCulture), NpgsqlDbType.Double, ct);
            }
            await w.CompleteAsync(ct);
        }
        await Exec(conn, $"""
            insert into shapes (feed_id, shape_id, geom)
            select {feedId}, shape_id, st_makeline(st_setsrid(st_makepoint(lon, lat), 4326) order by seq)::geography
            from tmp_shape_pts group by shape_id having count(*) >= 2;
            drop table tmp_shape_pts;
            """, ct);
    }

    /// <summary>Returns each service's end date, or null when the feed has no calendar.txt.</summary>
    private static async Task<Dictionary<string, DateOnly>?> LoadCalendarAsync(NpgsqlConnection conn, int feedId, Stream? s, CancellationToken ct)
    {
        if (s is null) return null;
        var ends = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        using var csv = new CsvReader(s);
        string[] days = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];
        var dayCols = days.Select(csv.Column).ToArray();
        int id = csv.Column("service_id"), start = csv.Column("start_date"), end = csv.Column("end_date");
        await using var w = await conn.BeginBinaryImportAsync("copy calendar (feed_id, service_id, days, start_date, end_date) from stdin (format binary)", ct);
        while (csv.Read())
        {
            short mask = 0;
            for (var i = 0; i < 7; i++) if (csv[dayCols[i]] == "1") mask |= (short)(1 << i);
            await w.StartRowAsync(ct);
            await w.WriteAsync(feedId, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(csv[id], NpgsqlDbType.Text, ct);
            await w.WriteAsync(mask, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(GtfsTime.ParseDate(csv[start]), NpgsqlDbType.Date, ct);
            var endDate = GtfsTime.ParseDate(csv[end]);
            ends[csv[id]] = endDate;
            await w.WriteAsync(endDate, NpgsqlDbType.Date, ct);
        }
        await w.CompleteAsync(ct);
        return ends;
    }

    /// <summary>Returns services that have an added service date (exception_type 1) on or after <paramref name="from"/>.</summary>
    private static async Task<HashSet<string>> LoadCalendarDatesAsync(NpgsqlConnection conn, int feedId, Stream? s, DateOnly from, CancellationToken ct)
    {
        var added = new HashSet<string>(StringComparer.Ordinal);
        if (s is null) return added;
        using var csv = new CsvReader(s);
        int id = csv.Column("service_id"), date = csv.Column("date"), type = csv.Column("exception_type");
        await using var w = await conn.BeginBinaryImportAsync("copy calendar_dates (feed_id, service_id, date, exception_type) from stdin (format binary)", ct);
        while (csv.Read())
        {
            await w.StartRowAsync(ct);
            await w.WriteAsync(feedId, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(csv[id], NpgsqlDbType.Text, ct);
            var d = GtfsTime.ParseDate(csv[date]);
            var t = short.Parse(csv[type]);
            if (t == 1 && d >= from) added.Add(csv[id]);
            await w.WriteAsync(d, NpgsqlDbType.Date, ct);
            await w.WriteAsync(t, NpgsqlDbType.Smallint, ct);
        }
        await w.CompleteAsync(ct);
        return added;
    }

    private async Task<long> LoadStopTimesAsync(NpgsqlConnection conn, int feedId, Stream s, HashSet<string> busTrips, CancellationToken ct)
    {
        var part = $"stop_times_f{feedId}";
        await Exec(conn, $"create table {part} partition of stop_times for values in ({feedId})", ct);
        long n = 0;
        using (var csv = new CsvReader(s))
        {
            int trip = csv.Column("trip_id"), arr = csv.Column("arrival_time"), dep = csv.Column("departure_time"),
                stop = csv.Column("stop_id"), seq = csv.Column("stop_sequence");
            await using var w = await conn.BeginBinaryImportAsync($"copy {part} (feed_id, trip_id, stop_sequence, stop_id, arrival_s, departure_s) from stdin (format binary)", ct);
            while (csv.Read())
            {
                if (!busTrips.Contains(csv[trip])) continue;
                var a = csv.Optional(arr); var d = csv.Optional(dep);
                if (a is null && d is null) continue; // untimed stop: nothing to compare a delay against
                var arrival = GtfsTime.ParseSeconds(a ?? d!);
                var departure = d is null ? arrival : GtfsTime.ParseSeconds(d);
                await w.StartRowAsync(ct);
                await w.WriteAsync(feedId, NpgsqlDbType.Integer, ct);
                await w.WriteAsync(csv[trip], NpgsqlDbType.Text, ct);
                await w.WriteAsync(int.Parse(csv[seq]), NpgsqlDbType.Integer, ct);
                await w.WriteAsync(csv[stop], NpgsqlDbType.Text, ct);
                await w.WriteAsync(arrival, NpgsqlDbType.Integer, ct);
                await w.WriteAsync(departure, NpgsqlDbType.Integer, ct);
                if (++n % 1_000_000 == 0) logger.LogInformation("stop_times: {Rows} rows", n);
            }
            await w.CompleteAsync(ct);
        }
        await Exec(conn, $"alter table {part} add primary key (trip_id, stop_sequence); analyze {part};", ct, timeout: 1800);
        return n;
    }

    private async Task DropInactiveFeedsAsync(NpgsqlConnection conn, string? onlySha, CancellationToken ct)
    {
        var ids = new List<int>();
        await using (var cmd = new NpgsqlCommand(
            onlySha is null ? "select feed_id from gtfs_feeds where not active" : "select feed_id from gtfs_feeds where not active and sha256 = @s", conn))
        {
            if (onlySha is not null) cmd.Parameters.AddWithValue("s", onlySha);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) ids.Add(r.GetInt32(0));
        }
        foreach (var id in ids)
        {
            await Exec(conn, $"""
                drop table if exists stop_times_f{id};
                delete from routes where feed_id = {id};
                delete from stops where feed_id = {id};
                delete from trips where feed_id = {id};
                delete from shapes where feed_id = {id};
                delete from calendar where feed_id = {id};
                delete from calendar_dates where feed_id = {id};
                delete from gtfs_feeds where feed_id = {id};
                """, ct);
            logger.LogInformation("Dropped GTFS feed {FeedId}", id);
        }
    }

    private static async Task WriteText(NpgsqlBinaryImporter w, string? v, CancellationToken ct)
    {
        if (v is null) await w.WriteNullAsync(ct); else await w.WriteAsync(v, NpgsqlDbType.Text, ct);
    }

    private static async Task Exec(NpgsqlConnection conn, string sql, CancellationToken ct, NpgsqlTransaction? tx = null, int timeout = 600)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx) { CommandTimeout = timeout };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var f = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
    }
}
