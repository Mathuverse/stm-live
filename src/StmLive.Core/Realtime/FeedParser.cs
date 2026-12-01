using StmLive.Core.Gtfs;
using TransitRealtime;

namespace StmLive.Core.Realtime;

public sealed record VehicleRow(
    DateTimeOffset Ts, string VehicleId, string? TripId, string? RouteId, DateOnly? StartDate,
    double Lat, double Lon, float? Bearing, float? Speed, int? StopSequence, short? CurrentStatus, short? Occupancy);

public sealed record StopPredictionRow(
    string TripId, DateOnly StartDate, int StopSequence, string? StopId, string? RouteId,
    DateTimeOffset? PredictedAt, int? DelayS);

public sealed record ParsedVehicles(DateTimeOffset? HeaderTs, int Entities, IReadOnlyList<VehicleRow> Rows);
public sealed record ParsedTripUpdates(DateTimeOffset? HeaderTs, int Entities, IReadOnlyList<StopPredictionRow> Rows, int SkippedStops);

/// <summary>Turns GTFS-realtime protobuf into flat rows. Pure: no I/O, easy to test against the replay fixture.</summary>
public static class FeedParser
{
    public static FeedMessage Parse(ReadOnlySpan<byte> bytes) => FeedMessage.Parser.ParseFrom(bytes);

    public static ParsedVehicles Vehicles(FeedMessage feed, DateTimeOffset fallbackNow)
    {
        var header = HeaderTs(feed);
        var rows = new List<VehicleRow>(feed.Entity.Count);
        foreach (var e in feed.Entity)
        {
            if (e.IsDeleted || e.Vehicle is not { } v || v.Position is null) continue;
            var p = v.Position;
            if (p.Latitude == 0 && p.Longitude == 0) continue;
            var id = v.Vehicle?.HasId == true ? v.Vehicle.Id : e.Id;
            var ts = v.HasTimestamp ? DateTimeOffset.FromUnixTimeSeconds((long)v.Timestamp) : header ?? fallbackNow;
            var trip = v.Trip;
            rows.Add(new VehicleRow(
                ts, id,
                trip?.HasTripId == true ? trip.TripId : null,
                trip?.HasRouteId == true ? trip.RouteId : null,
                trip?.HasStartDate == true ? GtfsTime.ParseDate(trip.StartDate) : null,
                p.Latitude, p.Longitude,
                p.HasBearing ? p.Bearing : null,
                p.HasSpeed ? p.Speed : null,
                v.HasCurrentStopSequence ? (int)v.CurrentStopSequence : null,
                v.HasCurrentStatus ? (short)v.CurrentStatus : null,
                v.HasOccupancyStatus ? (short)v.OccupancyStatus : null));
        }
        return new ParsedVehicles(header, feed.Entity.Count, rows);
    }

    public static ParsedTripUpdates TripUpdates(FeedMessage feed, DateTimeOffset fallbackNow)
    {
        var header = HeaderTs(feed);
        var rows = new List<StopPredictionRow>(feed.Entity.Count * 20);
        var skipped = 0;
        foreach (var e in feed.Entity)
        {
            if (e.IsDeleted || e.TripUpdate is not { } tu || tu.Trip is not { HasTripId: true } trip) continue;
            if (trip.HasScheduleRelationship && trip.ScheduleRelationship != TripDescriptor.Types.ScheduleRelationship.Scheduled) continue;
            var startDate = trip.HasStartDate ? GtfsTime.ParseDate(trip.StartDate) : GtfsTime.LocalDate(header ?? fallbackNow);
            var route = trip.HasRouteId ? trip.RouteId : null;
            foreach (var u in tu.StopTimeUpdate)
            {
                if (!u.HasStopSequence) { skipped++; continue; } // matching needs the sequence: stop_id alone repeats on loop routes
                if (u.HasScheduleRelationship && u.ScheduleRelationship != TripUpdate.Types.StopTimeUpdate.Types.ScheduleRelationship.Scheduled) continue;
                var ev = u.Arrival ?? u.Departure;
                DateTimeOffset? at = ev is { HasTime: true } && ev.Time > 0 ? DateTimeOffset.FromUnixTimeSeconds(ev.Time) : null;
                int? delay = ev is { HasDelay: true } ? ev.Delay : null;
                if (at is null && delay is null) { skipped++; continue; }
                rows.Add(new StopPredictionRow(trip.TripId, startDate, (int)u.StopSequence, u.HasStopId ? u.StopId : null, route, at, delay));
            }
        }
        return new ParsedTripUpdates(header, feed.Entity.Count, rows, skipped);
    }

    private static DateTimeOffset? HeaderTs(FeedMessage feed) =>
        feed.Header is { HasTimestamp: true } h && h.Timestamp > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)h.Timestamp) : null;
}
