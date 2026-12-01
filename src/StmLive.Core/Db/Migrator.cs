using System.Reflection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace StmLive.Core.Db;

/// <summary>Applies embedded SQL migrations (Db/Migrations/NNN_name.sql) in order, once each.</summary>
public static class Migrator
{
    private const long LockKey = 0x5354_4D4C_6976_65; // "STMLive": one migrator at a time across ingest and web

    public static async Task<int> MigrateAsync(NpgsqlDataSource db, ILogger logger, CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using (var lockCmd = new NpgsqlCommand("select pg_advisory_lock(@k)", conn))
        {
            lockCmd.Parameters.AddWithValue("k", LockKey);
            await lockCmd.ExecuteNonQueryAsync(ct);
        }
        try
        {
            await Exec(conn, "create table if not exists schema_version (version int primary key, name text not null, applied_at timestamptz not null default now())", ct);
            var applied = new HashSet<int>();
            await using (var cmd = new NpgsqlCommand("select version from schema_version", conn))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) applied.Add(r.GetInt32(0));

            var count = 0;
            foreach (var (version, name, sql) in Scripts())
            {
                if (applied.Contains(version)) continue;
                await using var tx = await conn.BeginTransactionAsync(ct);
                await using (var cmd = new NpgsqlCommand(sql, conn, tx)) { cmd.CommandTimeout = 600; await cmd.ExecuteNonQueryAsync(ct); }
                await using (var cmd = new NpgsqlCommand("insert into schema_version (version, name) values (@v, @n)", conn, tx))
                {
                    cmd.Parameters.AddWithValue("v", version);
                    cmd.Parameters.AddWithValue("n", name);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
                logger.LogInformation("Applied migration {Version} {Name}", version, name);
                count++;
            }
            return count;
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("select pg_advisory_unlock(@k)", conn);
            unlock.Parameters.AddWithValue("k", LockKey);
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    /// <summary>Highest migration version shipped in this build.</summary>
    public static int LatestVersion => Scripts().Max(s => s.Version);

    public static async Task<bool> IsUpToDateAsync(NpgsqlDataSource db, CancellationToken ct = default)
    {
        try
        {
            await using var cmd = db.CreateCommand("select coalesce(max(version), 0) from schema_version");
            var v = (int)(await cmd.ExecuteScalarAsync(ct))!;
            return v >= LatestVersion;
        }
        catch (PostgresException) { return false; }
    }

    private static IEnumerable<(int Version, string Name, string Sql)> Scripts()
    {
        var asm = typeof(Migrator).Assembly;
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.Contains(".Db.Migrations.") && n.EndsWith(".sql")).Order())
        {
            var file = res[(res.IndexOf(".Db.Migrations.", StringComparison.Ordinal) + ".Db.Migrations.".Length)..];
            var us = file.IndexOf('_');
            // Embedded names of files starting with a digit get a leading underscore: _001_init.sql
            var trimmed = file.TrimStart('_');
            us = trimmed.IndexOf('_');
            var version = int.Parse(trimmed[..us]);
            using var s = asm.GetManifestResourceStream(res)!;
            using var reader = new StreamReader(s);
            yield return (version, trimmed[(us + 1)..^4], reader.ReadToEnd());
        }
    }

    private static async Task Exec(NpgsqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
