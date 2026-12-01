using System.Text;
using StmLive.Core.Delay;
using StmLive.Core.Gtfs;
using StmLive.Core.Realtime;

namespace StmLive.Tests;

public class CsvReaderTests
{
    private static CsvReader Read(string text) => new(new MemoryStream(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray()));

    [Fact]
    public void Reads_quoted_fields_bom_and_crlf()
    {
        using var csv = Read("stop_id,stop_name\r\n1,\"Côte-des-Neiges, \"\"Nord\"\"\"\r\n\r\n2,Plain\r\n");
        csv.Column("stop_id").ShouldBe(0);
        csv.Read().ShouldBeTrue();
        csv[1].ShouldBe("Côte-des-Neiges, \"Nord\"");
        csv.Read().ShouldBeTrue();
        csv[0].ShouldBe("2");
        csv[1].ShouldBe("Plain");
        csv.Read().ShouldBeFalse();
    }

    [Fact]
    public void Missing_optional_column_is_minus_one_and_null()
    {
        using var csv = Read("a,b\n1,\n");
        csv.ColumnOrMinusOne("c").ShouldBe(-1);
        csv.Read().ShouldBeTrue();
        csv.Optional(csv.Column("b")).ShouldBeNull();
        csv.Optional(-1).ShouldBeNull();
    }
}

public class GtfsTimeTests
{
    [Theory]
    [InlineData("05:58:00", 21480)]
    [InlineData("25:10:05", 90605)]
    public void Parses_times_past_midnight(string s, int expected) => GtfsTime.ParseSeconds(s).ShouldBe(expected);

    [Fact]
    public void Service_day_time_is_noon_minus_12h_on_dst_days()
    {
        // 2026-11-01: clocks go back at 02:00 EDT -> 01:00 EST. "08:00:00" must be 08:00 EST (13:00 UTC).
        // Midnight + 8 h would land on 12:00 UTC (07:00 EST), an hour off: that's the bug the rule avoids.
        var t = GtfsTime.ToInstant(new DateOnly(2026, 11, 1), 8 * 3600);
        t.ShouldBe(new DateTimeOffset(2026, 11, 1, 13, 0, 0, TimeSpan.Zero));
        // A normal day: 08:00 EST = 13:00 UTC
        GtfsTime.ToInstant(new DateOnly(2026, 11, 30), 8 * 3600).ShouldBe(new DateTimeOffset(2026, 11, 30, 13, 0, 0, TimeSpan.Zero));
    }
}

public class DelayHistogramTests
{
    [Theory]
    [InlineData(-301, 0)]
    [InlineData(-300, 1)]
    [InlineData(-1, 5)]
    [InlineData(0, 6)]
    [InlineData(1799, 35)]
    [InlineData(1800, 36)]
    public void Bins_match_sql_width_bucket(int delay, int bin) => DelayHistogram.BinOf(delay).ShouldBe(bin);

    [Fact]
    public void Quantiles_and_on_time_share()
    {
        var h = new DelayHistogram();
        foreach (var d in new[] { -90, -30, 10, 20, 50, 70, 130, 200, 400, 900 }) h.Add(d);
        h.N.ShouldBe(10);
        h.Quantile(0.5)!.Value.ShouldBeInRange(30, 90);
        h.OnTimeShare()!.Value.ShouldBe(0.7, 1e-9); // -30..200 inside [-60, 300)
        new DelayHistogram().Quantile(0.5).ShouldBeNull();
    }
}

public class FeedParserTests
{
    [Fact]
    public void Parses_every_recorded_vehicle_snapshot()
    {
        var files = Fixtures.Replay("vehicles");
        files.Length.ShouldBeGreaterThan(5);
        foreach (var f in files)
        {
            var parsed = FeedParser.Vehicles(FeedParser.Parse(Fixtures.Bytes(f)), DateTimeOffset.UnixEpoch);
            parsed.HeaderTs.ShouldNotBeNull();
            parsed.Rows.Count.ShouldBeGreaterThan(100);
            parsed.Rows.ShouldAllBe(r => r.VehicleId.Length > 0 && r.Lat > 45 && r.Lat < 46 && r.Lon > -74.2 && r.Lon < -73.3);
            parsed.Rows.Count(r => r.TripId != null).ShouldBeGreaterThan(parsed.Rows.Count * 9 / 10);
        }
    }

    [Fact]
    public void Parses_trip_updates_with_sequences_and_times()
    {
        var parsed = FeedParser.TripUpdates(FeedParser.Parse(Fixtures.Bytes(Fixtures.Replay("trips")[0])), DateTimeOffset.UnixEpoch);
        parsed.Rows.Count.ShouldBeGreaterThan(1000);
        parsed.SkippedStops.ShouldBe(0);
        parsed.Rows.ShouldAllBe(r => r.PredictedAt != null && r.StopSequence > 0);
        // Canceled and added trips are not predictions for scheduled stops.
        parsed.Rows.Select(r => r.TripId).Distinct().Count().ShouldBeLessThan(parsed.Entities);
    }
}

internal static class Fixtures
{
    public static string Dir => Path.Combine(AppContext.BaseDirectory, "fixtures");
    public static string[] Replay(string feed) => Directory.GetFiles(Path.Combine(Dir, "replay"), $"*_{feed}.pb.gz").Order(StringComparer.Ordinal).ToArray();
    public static string GtfsZip => Path.Combine(Dir, "gtfs-trimmed.zip");
    public static readonly DateOnly RecordedOn = new(2026, 11, 30);

    public static byte[] Bytes(string gz)
    {
        using var s = new System.IO.Compression.GZipStream(File.OpenRead(gz), System.IO.Compression.CompressionMode.Decompress);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
