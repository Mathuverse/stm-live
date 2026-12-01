using StmLive.Core.Realtime;

namespace StmLive.Ingest;

/// <summary>`dotnet run -- inspect file.pb[.gz]`: summarize a recorded GTFS-realtime snapshot.</summary>
public static class Inspect
{
    public static int Run(string path)
    {
        var bytes = path.EndsWith(".gz") ? Decompress(path) : File.ReadAllBytes(path);
        var feed = FeedParser.Parse(bytes);
        var now = DateTimeOffset.UtcNow;
        Console.WriteLine($"header ts={feed.Header.Timestamp} version={feed.Header.GtfsRealtimeVersion} entities={feed.Entity.Count}");
        var withVehicle = feed.Entity.Count(e => e.Vehicle is not null);
        var withTrip = feed.Entity.Count(e => e.TripUpdate is not null);
        Console.WriteLine($"vehicle entities={withVehicle} tripUpdate entities={withTrip}");
        if (withVehicle > 0)
        {
            var v = FeedParser.Vehicles(feed, now);
            Console.WriteLine($"vehicle rows={v.Rows.Count} withTrip={v.Rows.Count(r => r.TripId != null)} withRoute={v.Rows.Count(r => r.RouteId != null)} withStartDate={v.Rows.Count(r => r.StartDate != null)} bearing={v.Rows.Count(r => r.Bearing != null)} speed={v.Rows.Count(r => r.Speed != null)} seq={v.Rows.Count(r => r.StopSequence != null)} occ={v.Rows.Count(r => r.Occupancy != null)}");
            Console.WriteLine("sample: " + feed.Entity.First(e => e.Vehicle != null));
        }
        if (withTrip > 0)
        {
            var t = FeedParser.TripUpdates(feed, now);
            Console.WriteLine($"stop rows={t.Rows.Count} skipped={t.SkippedStops} withTime={t.Rows.Count(r => r.PredictedAt != null)} withDelay={t.Rows.Count(r => r.DelayS != null)} withStopId={t.Rows.Count(r => r.StopId != null)} withRoute={t.Rows.Count(r => r.RouteId != null)}");
            var e = feed.Entity.First(x => x.TripUpdate != null).TripUpdate;
            Console.WriteLine($"sample trip: {e.Trip} vehicle={e.Vehicle} ts={e.Timestamp} stops={e.StopTimeUpdate.Count}");
            foreach (var u in e.StopTimeUpdate.Take(3)) Console.WriteLine("  " + u);
            var rels = feed.Entity.Where(x => x.TripUpdate != null).GroupBy(x => x.TripUpdate.Trip.ScheduleRelationship).Select(g => $"{g.Key}:{g.Count()}");
            Console.WriteLine("trip schedule relationships: " + string.Join(", ", rels));
        }
        return 0;
    }

    private static byte[] Decompress(string path)
    {
        using var f = File.OpenRead(path);
        using var gz = new System.IO.Compression.GZipStream(f, System.IO.Compression.CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }
}
