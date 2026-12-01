using System.IO.Compression;
using StmLive.Core.Realtime;

namespace StmLive.Ingest;

/// <summary>`dotnet run -- fixture-trips dir`: prints every trip_id in a replay folder (used to trim the test GTFS).</summary>
public static class FixtureTrips
{
    public static int Run(string dir)
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var f in Directory.GetFiles(dir, "*.pb.gz"))
        {
            using var s = new GZipStream(File.OpenRead(f), CompressionMode.Decompress);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            foreach (var e in FeedParser.Parse(ms.ToArray()).Entity)
            {
                if (e.TripUpdate?.Trip?.HasTripId == true) ids.Add(e.TripUpdate.Trip.TripId);
                if (e.Vehicle?.Trip?.HasTripId == true) ids.Add(e.Vehicle.Trip.TripId);
            }
        }
        foreach (var id in ids) Console.WriteLine(id);
        return 0;
    }
}
