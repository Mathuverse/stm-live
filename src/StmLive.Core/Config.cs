using Microsoft.Extensions.Configuration;
using Npgsql;

namespace StmLive.Core;

public sealed class StmOptions
{
    public string? ApiKey { get; set; }
    public string BaseUrl { get; set; } = "https://api.stm.info/pub/od/gtfs-rt/ic/v2/";
    public string StaticUrl { get; set; } = "https://www.stm.info/sites/default/files/gtfs/gtfs_stm.zip";
    public int PollSeconds { get; set; } = 30;
    /// <summary>Writable folder for the downloaded GTFS zip (a volume, not tmpfs: tmpfs counts against the memory limit).</summary>
    public string DataDir { get; set; } = "/var/lib/stm-live";
    /// <summary>When set, every raw poll is also saved here (gzipped) to build replay fixtures.</summary>
    public string? RecordDir { get; set; }
    /// <summary>When set, polls read recorded snapshots from here instead of calling the STM API.</summary>
    public string? ReplayDir { get; set; }
}

public static class ConfigExtensions
{
    /// <summary>
    /// Connection string from ConnectionStrings:Default, with the password taken from the Docker secret
    /// <c>pg_transit_password</c> when present (mounted at /run/secrets and read with AddKeyPerFile).
    /// </summary>
    public static NpgsqlDataSource CreateDataSource(this IConfiguration config, string appName)
    {
        var cs = new NpgsqlConnectionStringBuilder(config.GetConnectionString("Default")
            ?? "Host=localhost;Port=5433;Database=transit;Username=transit;Password=transit")
        {
            ApplicationName = appName,
            MaxPoolSize = 10,
        };
        if (config["pg_transit_password"] is { Length: > 0 } pw) cs.Password = pw.Trim();
        return new NpgsqlDataSourceBuilder(cs.ConnectionString).Build();
    }

    public static StmOptions GetStmOptions(this IConfiguration config)
    {
        var o = config.GetSection("Stm").Get<StmOptions>() ?? new StmOptions();
        o.ApiKey ??= (config["STM_API_KEY"] ?? config["stm_api_key"])?.Trim();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) o.ApiKey = null;
        return o;
    }
}
