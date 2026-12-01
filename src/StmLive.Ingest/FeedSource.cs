using System.IO.Compression;
using System.Net;
using StmLive.Core;

namespace StmLive.Ingest;

public sealed record FeedFetch(byte[]? Body, int? Status, string? Error, TimeSpan? RetryAfter);

public interface IFeedSource
{
    bool Configured { get; }
    Task<FeedFetch> FetchAsync(string feed, CancellationToken ct);
}

/// <summary>Calls the STM GTFS-realtime v2 API (header <c>apiKey</c>), optionally recording each response.</summary>
public sealed class StmFeedSource(HttpClient http, StmOptions opt, ILogger<StmFeedSource> logger) : IFeedSource
{
    public static readonly IReadOnlyDictionary<string, string> Paths = new Dictionary<string, string>
    {
        ["vehicles"] = "vehiclePositions",
        ["trips"] = "tripUpdates",
    };

    public bool Configured => opt.ApiKey is not null;

    public async Task<FeedFetch> FetchAsync(string feed, CancellationToken ct)
    {
        if (opt.ApiKey is null) return new FeedFetch(null, null, "STM_API_KEY not configured", null);
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(opt.BaseUrl), Paths[feed]));
        req.Headers.Add("apiKey", opt.ApiKey);
        req.Headers.Accept.ParseAdd("application/x-protobuf");
        try
        {
            using var res = await http.SendAsync(req, ct);
            var body = await res.Content.ReadAsByteArrayAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                var retry = res.Headers.RetryAfter?.Delta ?? (res.Headers.RetryAfter?.Date is { } d ? d - DateTimeOffset.UtcNow : null);
                var text = body.Length < 500 ? System.Text.Encoding.UTF8.GetString(body) : $"{body.Length} bytes";
                return new FeedFetch(null, (int)res.StatusCode, $"HTTP {(int)res.StatusCode}: {text}", retry);
            }
            if (opt.RecordDir is { } dir) await RecordAsync(dir, feed, body, ct);
            return new FeedFetch(body, (int)HttpStatusCode.OK, null, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new FeedFetch(null, null, e.GetType().Name + ": " + e.Message, null);
        }
    }

    private async Task RecordAsync(string dir, string feed, byte[] body, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}_{feed}.pb.gz");
            await using var f = File.Create(path);
            await using var gz = new GZipStream(f, CompressionLevel.SmallestSize);
            await gz.WriteAsync(body, ct);
        }
        catch (IOException e) { logger.LogWarning(e, "Could not record {Feed} snapshot", feed); }
    }
}

/// <summary>
/// Plays recorded snapshots (<c>yyyyMMddTHHmmssZ_feed.pb.gz</c>) in order, one per poll, looping at the end.
/// Used for tests and for running the stack without an STM key.
/// </summary>
public sealed class ReplayFeedSource : IFeedSource
{
    private readonly Dictionary<string, string[]> _files;
    private readonly Dictionary<string, int> _pos = new();

    public ReplayFeedSource(string dir)
    {
        _files = StmFeedSource.Paths.Keys.ToDictionary(f => f,
            f => Directory.GetFiles(dir, $"*_{f}.pb.gz").Order(StringComparer.Ordinal).ToArray());
    }

    public bool Configured => _files.Values.Any(f => f.Length > 0);

    public Task<FeedFetch> FetchAsync(string feed, CancellationToken ct)
    {
        var files = _files[feed];
        if (files.Length == 0) return Task.FromResult(new FeedFetch(null, null, "no replay files", null));
        var i = _pos.GetValueOrDefault(feed);
        _pos[feed] = (i + 1) % files.Length;
        using var f = File.OpenRead(files[i]);
        using var gz = new GZipStream(f, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return Task.FromResult(new FeedFetch(ms.ToArray(), 200, null, null));
    }
}
