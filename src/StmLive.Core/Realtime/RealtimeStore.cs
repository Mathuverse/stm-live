using Npgsql;
using NpgsqlTypes;

namespace StmLive.Core.Realtime;

public sealed record TripUpdateResult(int Predictions, int Finalized);

/// <summary>Writes parsed feeds. Every method takes "now" so tests can replay a fixture deterministically.</summary>
public sealed class RealtimeStore(NpgsqlDataSource db)
{
    public async Task<long> LogPollAsync(string feed, DateTimeOffset startedAt, DateTimeOffset? headerTs, int? status, int? entities, int? bytes,
        int durationMs, string? error, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            insert into feed_polls (feed, started_at, header_ts, http_status, entities, bytes, duration_ms, error)
            values (@f, @s, @h, @st, @e, @b, @d, @err) returning poll_id
            """);
        cmd.Parameters.AddWithValue("f", feed);
        cmd.Parameters.AddWithValue("s", startedAt.ToUniversalTime());
        cmd.Parameters.Add(new NpgsqlParameter("h", NpgsqlDbType.TimestampTz) { Value = (object?)headerTs?.ToUniversalTime() ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("st", NpgsqlDbType.Integer) { Value = (object?)status ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("e", NpgsqlDbType.Integer) { Value = (object?)entities ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("b", NpgsqlDbType.Integer) { Value = (object?)bytes ?? DBNull.Value });
        cmd.Parameters.AddWithValue("d", durationMs);
        cmd.Parameters.Add(new NpgsqlParameter("err", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task LogGapAsync(string feed, DateTimeOffset from, DateTimeOffset to, string reason, CancellationToken ct = default)
    {
        await using var cmd = db.CreateCommand("insert into feed_gaps (feed, started_at, ended_at, reason) values (@f, @s, @e, @r)");
        cmd.Parameters.AddWithValue("f", feed);
        cmd.Parameters.AddWithValue("s", from.ToUniversalTime());
        cmd.Parameters.AddWithValue("e", to.ToUniversalTime());
        cmd.Parameters.AddWithValue("r", reason);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Stores positions whose vehicle timestamp moved forward, refreshes the latest snapshot, notifies listeners.</summary>
    public async Task<int> WriteVehiclesAsync(long pollId, IReadOnlyList<VehicleRow> rows, CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await Exec(conn, tx, """
            create temp table cur_vp (ts timestamptz, vehicle_id text, trip_id text, route_id text, start_date date, lat float8, lon float8,
              bearing real, speed real, stop_sequence int, current_status smallint, occupancy smallint) on commit drop
            """, ct);
        await using (var w = await conn.BeginBinaryImportAsync("copy cur_vp from stdin (format binary)", ct))
        {
            foreach (var r in rows)
            {
                await w.StartRowAsync(ct);
                await w.WriteAsync(r.Ts.ToUniversalTime(), NpgsqlDbType.TimestampTz, ct);
                await w.WriteAsync(r.VehicleId, NpgsqlDbType.Text, ct);
                await Nullable(w, r.TripId, NpgsqlDbType.Text, ct);
                await Nullable(w, r.RouteId, NpgsqlDbType.Text, ct);
                await Nullable(w, r.StartDate, NpgsqlDbType.Date, ct);
                await w.WriteAsync(r.Lat, NpgsqlDbType.Double, ct);
                await w.WriteAsync(r.Lon, NpgsqlDbType.Double, ct);
                await Nullable(w, r.Bearing, NpgsqlDbType.Real, ct);
                await Nullable(w, r.Speed, NpgsqlDbType.Real, ct);
                await Nullable(w, r.StopSequence, NpgsqlDbType.Integer, ct);
                await Nullable(w, r.CurrentStatus, NpgsqlDbType.Smallint, ct);
                await Nullable(w, r.Occupancy, NpgsqlDbType.Smallint, ct);
            }
            await w.CompleteAsync(ct);
        }
        int inserted;
        await using (var cmd = new NpgsqlCommand($"""
            with fresh as (
              select distinct on (c.vehicle_id) c.* from cur_vp c
              left join vehicle_latest l on l.vehicle_id = c.vehicle_id
              where l.vehicle_id is null or c.ts > l.ts
              order by c.vehicle_id, c.ts desc
            ), ins as (
              insert into vehicle_positions (ts, vehicle_id, trip_id, route_id, start_date, lat, lon, bearing, speed, stop_sequence, current_status, occupancy, poll_id)
              select ts, vehicle_id, trip_id, route_id, start_date, lat, lon, bearing, speed, stop_sequence, current_status, occupancy, {pollId} from fresh
              returning 1
            ), up as (
              insert into vehicle_latest (vehicle_id, ts, trip_id, route_id, start_date, lat, lon, bearing, speed, stop_sequence, current_status, occupancy, poll_id)
              select vehicle_id, ts, trip_id, route_id, start_date, lat, lon, bearing, speed, stop_sequence, current_status, occupancy, {pollId} from fresh
              on conflict (vehicle_id) do update set ts = excluded.ts, trip_id = excluded.trip_id, route_id = excluded.route_id,
                start_date = excluded.start_date, lat = excluded.lat, lon = excluded.lon, bearing = excluded.bearing, speed = excluded.speed,
                stop_sequence = excluded.stop_sequence, current_status = excluded.current_status, occupancy = excluded.occupancy, poll_id = excluded.poll_id
              returning 1
            )
            select (select count(*) from ins)::int
            """, conn, tx))
            inserted = (int)(await cmd.ExecuteScalarAsync(ct))!;
        await Exec(conn, tx, $"select pg_notify('positions', '{pollId}')", ct);
        await tx.CommitAsync(ct);
        return inserted;
    }

    /// <summary>
    /// Upserts stop predictions and finalizes stops the bus has passed into <c>stop_delays</c>.
    /// A stop counts as passed when it drops out of its trip's update while later stops remain, or
    /// when the whole trip has been missing for over 2 minutes and the last prediction is not in the future.
    /// </summary>
    public async Task<TripUpdateResult> WriteTripUpdatesAsync(IReadOnlyList<StopPredictionRow> rows, DateTimeOffset now, CancellationToken ct = default)
    {
        now = now.ToUniversalTime();
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await Exec(conn, tx, """
            create temp table cur_tu (trip_id text, start_date date, stop_sequence int, stop_id text, route_id text, predicted_at timestamptz, delay_s int) on commit drop
            """, ct);
        await using (var w = await conn.BeginBinaryImportAsync("copy cur_tu from stdin (format binary)", ct))
        {
            foreach (var r in rows)
            {
                await w.StartRowAsync(ct);
                await w.WriteAsync(r.TripId, NpgsqlDbType.Text, ct);
                await w.WriteAsync(r.StartDate, NpgsqlDbType.Date, ct);
                await w.WriteAsync(r.StopSequence, NpgsqlDbType.Integer, ct);
                await Nullable(w, r.StopId, NpgsqlDbType.Text, ct);
                await Nullable(w, r.RouteId, NpgsqlDbType.Text, ct);
                await Nullable(w, r.PredictedAt, NpgsqlDbType.TimestampTz, ct);
                await Nullable(w, r.DelayS, NpgsqlDbType.Integer, ct);
            }
            await w.CompleteAsync(ct);
        }
        await Exec(conn, tx, "create index on cur_tu (trip_id, start_date); analyze cur_tu", ct);

        int finalized;
        await using (var cmd = new NpgsqlCommand("""
            with mins as (
              select trip_id, start_date, min(stop_sequence) as min_seq from cur_tu group by 1, 2
            ), passed as (
              delete from trip_predictions p using mins m
              where p.trip_id = m.trip_id and p.start_date = m.start_date and p.stop_sequence < m.min_seq
              returning p.*
            ), gone as (
              delete from trip_predictions p
              where p.seen_at < @now - interval '2 minutes'
                and not exists (select 1 from mins m where m.trip_id = p.trip_id and m.start_date = p.start_date)
              returning p.*
            ), done as (
              select * from passed
              union all
              select * from gone where coalesce(predicted_at, @now) <= @now + interval '1 minute'
            ), feed as (
              select feed_id from gtfs_feeds where active
            ), matched as (
              select d.*, st.stop_id as sched_stop_id,
                     ((d.start_date + time '12:00') at time zone 'America/Montreal') - interval '12 hours'
                       + make_interval(secs => st.arrival_s) as scheduled_at,
                     coalesce(t.route_id, d.route_id) as route
              from done d
              join feed f on true
              join stop_times st on st.feed_id = f.feed_id and st.trip_id = d.trip_id and st.stop_sequence = d.stop_sequence
              left join trips t on t.feed_id = f.feed_id and t.trip_id = d.trip_id
            ), obs as (
              select *, coalesce(predicted_at, scheduled_at + make_interval(secs => delay_s)) as observed_at from matched
            ), ins as (
              insert into stop_delays (scheduled_at, trip_id, start_date, route_id, stop_id, stop_sequence, observed_at, delay_s)
              select scheduled_at, trip_id, start_date, route, coalesce(stop_id, sched_stop_id), stop_sequence, observed_at,
                     extract(epoch from observed_at - scheduled_at)::int
              from obs
              where route is not null
                and abs(extract(epoch from observed_at - scheduled_at)) < 3 * 3600   -- a 3 h "delay" is a matching error, not a delay
              returning 1
            )
            select (select count(*) from ins)::int
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("now", now);
            finalized = (int)(await cmd.ExecuteScalarAsync(ct))!;
        }

        await using (var cmd = new NpgsqlCommand("""
            insert into trip_predictions (trip_id, start_date, stop_sequence, stop_id, route_id, predicted_at, delay_s, seen_at)
            select distinct on (trip_id, start_date, stop_sequence) trip_id, start_date, stop_sequence, stop_id, route_id, predicted_at, delay_s, @now
            from cur_tu order by trip_id, start_date, stop_sequence
            on conflict (trip_id, start_date, stop_sequence) do update
              set predicted_at = excluded.predicted_at, delay_s = excluded.delay_s, stop_id = excluded.stop_id,
                  route_id = coalesce(excluded.route_id, trip_predictions.route_id), seen_at = excluded.seen_at
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("now", now);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Each live bus gets the predicted delay at its next stop, for colouring on the map.
        await Exec(conn, tx, """
            update vehicle_latest v set delay_s = x.delay_s
            from (
              select distinct on (p.trip_id, p.start_date) p.trip_id, p.start_date,
                     extract(epoch from p.predicted_at - (((p.start_date + time '12:00') at time zone 'America/Montreal')
                       - interval '12 hours' + make_interval(secs => st.arrival_s)))::int as delay_s
              from trip_predictions p
              join gtfs_feeds f on f.active
              join stop_times st on st.feed_id = f.feed_id and st.trip_id = p.trip_id and st.stop_sequence = p.stop_sequence
              where p.predicted_at is not null
              order by p.trip_id, p.start_date, p.stop_sequence
            ) x
            where v.trip_id = x.trip_id and v.start_date = x.start_date
            """, ct);

        await tx.CommitAsync(ct);
        return new TripUpdateResult(rows.Count, finalized);
    }

    private static async Task Nullable<T>(NpgsqlBinaryImporter w, T? v, NpgsqlDbType type, CancellationToken ct) where T : struct
    {
        if (v is null) await w.WriteNullAsync(ct);
        else if (v.Value is DateTimeOffset dto) await w.WriteAsync(dto.ToUniversalTime(), type, ct); // Npgsql accepts UTC offsets only
        else await w.WriteAsync(v.Value, type, ct);
    }

    private static async Task Nullable(NpgsqlBinaryImporter w, string? v, NpgsqlDbType type, CancellationToken ct)
    {
        if (v is null) await w.WriteNullAsync(ct); else await w.WriteAsync(v, type, ct);
    }

    private static async Task Exec(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
