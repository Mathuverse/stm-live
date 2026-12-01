using Microsoft.Extensions.Logging;
using Npgsql;

namespace StmLive.Core.Db;

public sealed record RetentionOptions(int PositionDays = 7, int DelayDays = 90, int PollDays = 90);

/// <summary>Daily partitions ahead of time, drops expired ones, and rolls stop delays up into hourly histograms.</summary>
public sealed class Maintenance(NpgsqlDataSource db, ILogger<Maintenance> logger)
{
    public static readonly string[] PartitionedTables = ["vehicle_positions", "stop_delays"];

    /// <summary>Creates UTC-day partitions from yesterday to <paramref name="daysAhead"/> days ahead (idempotent).</summary>
    public async Task EnsurePartitionsAsync(DateTimeOffset now, int daysAhead = 3, CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        foreach (var table in PartitionedTables)
            for (var d = today.AddDays(-1); d <= today.AddDays(daysAhead); d = d.AddDays(1))
            {
                var name = $"{table}_{d:yyyyMMdd}";
                var sql = $"""
                    create table if not exists {name} partition of {table}
                      for values from ('{d:yyyy-MM-dd} 00:00+00') to ('{d.AddDays(1):yyyy-MM-dd} 00:00+00')
                    """;
                await using var cmd = new NpgsqlCommand(sql, conn);
                await cmd.ExecuteNonQueryAsync(ct);
                var index = table == "vehicle_positions" ? $"create index if not exists {name}_veh on {name} (vehicle_id, ts)"
                                                        : $"create index if not exists {name}_route on {name} (route_id, scheduled_at)";
                await using var idx = new NpgsqlCommand(index, conn);
                await idx.ExecuteNonQueryAsync(ct);
            }
    }

    /// <summary>Drops whole-day partitions older than the retention window. Returns dropped partition names.</summary>
    public async Task<List<string>> ApplyRetentionAsync(DateTimeOffset now, RetentionOptions opt, CancellationToken ct = default)
    {
        var dropped = new List<string>();
        await using var conn = await db.OpenConnectionAsync(ct);
        foreach (var (table, days) in new[] { ("vehicle_positions", opt.PositionDays), ("stop_delays", opt.DelayDays) })
        {
            var cutoff = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-days);
            var names = new List<string>();
            await using (var cmd = new NpgsqlCommand("""
                select c.relname from pg_inherits i
                join pg_class c on c.oid = i.inhrelid join pg_class p on p.oid = i.inhparent
                where p.relname = @t
                """, conn))
            {
                cmd.Parameters.AddWithValue("t", table);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) names.Add(r.GetString(0));
            }
            foreach (var name in names)
            {
                // Partition day is the suffix; a partition covering [day, day+1) is expired when day+1 <= cutoff.
                if (!DateOnly.TryParseExact(name[(table.Length + 1)..], "yyyyMMdd", out var day) || day.AddDays(1) > cutoff) continue;
                await using var drop = new NpgsqlCommand($"drop table {name}", conn);
                await drop.ExecuteNonQueryAsync(ct);
                dropped.Add(name);
            }
        }
        await using (var cmd = new NpgsqlCommand("delete from feed_polls where started_at < @c", conn))
        {
            cmd.Parameters.AddWithValue("c", now.AddDays(-opt.PollDays).ToUniversalTime());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (dropped.Count > 0) logger.LogInformation("Retention dropped {Partitions}", string.Join(", ", dropped));
        return dropped;
    }

    /// <summary>
    /// Rolls complete hours of stop_delays into route_hourly. Waits 2 hours after an hour ends,
    /// since a bus can be that late and its delay only lands once it passes the stop.
    /// </summary>
    public async Task<int> AggregateAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var until = new DateTimeOffset(now.UtcDateTime.Date.AddHours(now.UtcDateTime.Hour), TimeSpan.Zero).AddHours(-2);
        await using var conn = await db.OpenConnectionAsync(ct);
        DateTimeOffset from;
        await using (var cmd = new NpgsqlCommand("select done_until from job_state where name = 'route_hourly'", conn))
        {
            var v = await cmd.ExecuteScalarAsync(ct);
            if (v is DateTime dt) from = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
            else
            {
                await using var min = new NpgsqlCommand("select date_trunc('hour', min(scheduled_at)) from stop_delays", conn);
                var m = await min.ExecuteScalarAsync(ct);
                if (m is not DateTime md) return 0;
                from = new DateTimeOffset(DateTime.SpecifyKind(md, DateTimeKind.Utc));
            }
        }
        if (from >= until) return 0;
        await using var tx = await conn.BeginTransactionAsync(ct);
        int rows;
        await using (var cmd = new NpgsqlCommand("""
            with b as (
              select date_trunc('hour', scheduled_at) as h, route_id, width_bucket(delay_s, -300, 1800, 35) as bin, count(*)::int as c
              from stop_delays where scheduled_at >= @from and scheduled_at < @until
              group by 1, 2, 3
            ), g as (select h, route_id, sum(c)::int as n from b group by 1, 2)
            insert into route_hourly (hour_start, route_id, n, hist)
            select g.h, g.route_id, g.n,
                   array(select coalesce((select c from b where b.h = g.h and b.route_id = g.route_id and b.bin = s.i), 0)
                         from generate_series(0, 36) s(i) order by s.i)
            from g
            on conflict (hour_start, route_id) do update set n = excluded.n, hist = excluded.hist
            """, conn, tx) { CommandTimeout = 600 })
        {
            cmd.Parameters.AddWithValue("from", from);
            cmd.Parameters.AddWithValue("until", until);
            rows = await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd = new NpgsqlCommand("""
            insert into job_state (name, done_until) values ('route_hourly', @u)
            on conflict (name) do update set done_until = excluded.done_until
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("u", until);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        if (rows > 0) logger.LogInformation("Aggregated {Rows} route-hours up to {Until:u}", rows, until);
        return rows;
    }
}
