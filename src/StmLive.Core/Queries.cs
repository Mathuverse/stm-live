using Dapper;
using Npgsql;
using StmLive.Core.Delay;

namespace StmLive.Core;

public sealed record RouteDto(string Id, string? ShortName, string? LongName, string? Color, string? TextColor);
public sealed record VehicleDto(string Id, double Lat, double Lon, float? Bearing, float? Speed, string? RouteId, string? TripId,
    int? DelayS, long Ts, short? Occupancy);
public sealed record StopDto(string Id, string? Code, string Name, double Lat, double Lon);
public sealed record NextStopDto(int Seq, string StopId, string Name, long ScheduledAt, long? PredictedAt, int? DelayS);
public sealed record TripDto(string TripId, string RouteId, string? Headsign, string? ShapeGeoJson, IReadOnlyList<NextStopDto> NextStops);
public sealed record HeatCell(string Key, int Hour, long N, double? MedianS, double? P90S, double? OnTime);
public sealed record StopHeatDto(string StopId, string Name, double Lat, double Lon, long N, double MedianS);
public sealed record FeedHealthDto(string Feed, long? LastPollAgeS, long? LastSuccessAgeS, int PollsLastHour, int ErrorsLastHour, int? LastEntities);
public sealed record HourCountDto(long Hour, long Vehicles, long Delays);
public sealed record GapDto(string Feed, long From, long? To, string? Reason);
public sealed record DataHealthDto(IReadOnlyList<FeedHealthDto> Feeds, IReadOnlyList<HourCountDto> PerHour, IReadOnlyList<GapDto> Gaps,
    long? FirstDataAt, long DelayRows, string? ScheduleVersion);

/// <summary>Read side shared by the web API. Plain SQL with Dapper; the active GTFS feed scopes every static lookup.</summary>
public sealed class Queries(NpgsqlDataSource db)
{
    public const string Tz = "America/Montreal";

    public async Task<IReadOnlyList<RouteDto>> RoutesAsync()
    {
        await using var c = await db.OpenConnectionAsync();
        var rows = await c.QueryAsync<RouteDto>("""
            select route_id as Id, short_name as ShortName, long_name as LongName, color as Color, text_color as TextColor
            from routes r join gtfs_feeds f on f.feed_id = r.feed_id and f.active
            where r.route_type = 3
            order by case when short_name ~ '^\d+$' then short_name::int else 100000 end, short_name
            """);
        return rows.ToList();
    }

    public async Task<IReadOnlyList<VehicleDto>> VehiclesAsync(TimeSpan maxAge)
    {
        await using var c = await db.OpenConnectionAsync();
        var rows = await c.QueryAsync<VehicleDto>("""
            select vehicle_id as Id, lat as Lat, lon as Lon, bearing as Bearing, speed as Speed, route_id as RouteId, trip_id as TripId,
                   delay_s as DelayS, extract(epoch from ts)::bigint as Ts, occupancy as Occupancy
            from vehicle_latest where ts > now() - @age
            """, new { age = maxAge });
        return rows.ToList();
    }

    public async Task<DateTimeOffset?> LatestVehicleTsAsync()
    {
        await using var c = await db.OpenConnectionAsync();
        var ts = await c.ExecuteScalarAsync<DateTime?>("select max(ts) from vehicle_latest");
        return ts is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null;
    }

    public async Task<TripDto?> TripAsync(string tripId)
    {
        await using var c = await db.OpenConnectionAsync();
        var trip = await c.QueryFirstOrDefaultAsync<(string RouteId, string? Headsign, string? Shape, int FeedId)>("""
            select t.route_id, t.headsign, st_asgeojson(s.geom, 5), t.feed_id
            from trips t join gtfs_feeds f on f.feed_id = t.feed_id and f.active
            left join shapes s on s.feed_id = t.feed_id and s.shape_id = t.shape_id
            where t.trip_id = @tripId
            """, new { tripId });
        if (trip.RouteId is null) return null;
        // Upcoming stops: live predictions when the trip is in the feed, else the schedule from now on.
        var stops = await c.QueryAsync<NextStopDto>("""
            with sd as (
              select coalesce((select start_date from vehicle_latest where trip_id = @tripId order by ts desc limit 1),
                              (now() at time zone 'America/Montreal')::date) as d
            )
            select st.stop_sequence as Seq, st.stop_id as StopId, s.name as Name,
                   extract(epoch from ((sd.d + time '12:00') at time zone 'America/Montreal') - interval '12 hours' + make_interval(secs => st.arrival_s))::bigint as ScheduledAt,
                   extract(epoch from p.predicted_at)::bigint as PredictedAt,
                   extract(epoch from p.predicted_at - (((sd.d + time '12:00') at time zone 'America/Montreal') - interval '12 hours' + make_interval(secs => st.arrival_s)))::int as DelayS
            from stop_times st cross join sd
            join stops s on s.feed_id = st.feed_id and s.stop_id = st.stop_id
            left join trip_predictions p on p.trip_id = st.trip_id and p.start_date = sd.d and p.stop_sequence = st.stop_sequence
            where st.feed_id = @feedId and st.trip_id = @tripId
              and (p.trip_id is not null or ((sd.d + time '12:00') at time zone 'America/Montreal') - interval '12 hours' + make_interval(secs => st.arrival_s) > now() - interval '2 minutes')
            order by st.stop_sequence limit 8
            """, new { tripId, feedId = trip.FeedId });
        return new TripDto(tripId, trip.RouteId, trip.Headsign, trip.Shape, stops.ToList());
    }

    public async Task<IReadOnlyList<StopDto>> RouteStopsAsync(string routeId)
    {
        await using var c = await db.OpenConnectionAsync();
        // Stops of the route's most common trip pattern in each direction, in travel order.
        var rows = await c.QueryAsync<StopDto>("""
            with f as (select feed_id from gtfs_feeds where active),
            shapes as (
              select t.direction_id, t.shape_id, count(*) as n from trips t join f using (feed_id)
              where t.route_id = @routeId group by 1, 2
            ),
            best as (select distinct on (direction_id) direction_id, shape_id from shapes order by direction_id, n desc),
            pick as (
              select distinct on (t.direction_id) t.trip_id
              from trips t join f using (feed_id)
              join best b on b.direction_id is not distinct from t.direction_id and b.shape_id is not distinct from t.shape_id
              where t.route_id = @routeId
              order by t.direction_id, t.trip_id
            )
            select distinct on (s.stop_id) s.stop_id as Id, s.code as Code, s.name as Name, st_y(s.geom::geometry) as Lat, st_x(s.geom::geometry) as Lon
            from pick p join f on true
            join stop_times st on st.feed_id = f.feed_id and st.trip_id = p.trip_id
            join stops s on s.feed_id = f.feed_id and s.stop_id = st.stop_id
            order by s.stop_id
            """, new { routeId });
        return rows.OrderBy(s => s.Name, StringComparer.Create(System.Globalization.CultureInfo.InvariantCulture, true)).ToList();
    }

    /// <summary>Route x hour grid (one weekday type) or, for one route, weekday x hour, from the hourly histograms.</summary>
    public async Task<IReadOnlyList<HeatCell>> HeatmapAsync(DateOnly from, DateOnly to, string? routeId, string dayType)
    {
        await using var c = await db.OpenConnectionAsync();
        var dowFilter = dayType switch
        {
            "saturday" => "and extract(isodow from hour_start at time zone 'America/Montreal') = 6",
            "sunday" => "and extract(isodow from hour_start at time zone 'America/Montreal') = 7",
            "weekday" => "and extract(isodow from hour_start at time zone 'America/Montreal') between 1 and 5",
            _ => "",
        };
        var keyExpr = routeId is null ? "route_id" : "extract(isodow from hour_start at time zone 'America/Montreal')::int::text";
        var rows = await c.QueryAsync<(string Key, int Hour, int[] Hist)>($"""
            select {keyExpr} as key, extract(hour from hour_start at time zone 'America/Montreal')::int as hour, hist
            from route_hourly
            where hour_start >= ((@from::date + time '00:00') at time zone 'America/Montreal')
              and hour_start <  ((@to::date + 1 + time '00:00') at time zone 'America/Montreal')
              and (@routeId::text is null or route_id = @routeId) {(routeId is null ? dowFilter : "")}
            """, new { from = from.ToDateTime(TimeOnly.MinValue), to = to.ToDateTime(TimeOnly.MinValue), routeId });
        return rows.GroupBy(r => (r.Key, r.Hour)).Select(g =>
        {
            var h = new DelayHistogram();
            foreach (var r in g) h.Add(r.Hist);
            return new HeatCell(g.Key.Key, g.Key.Hour, h.N, h.Quantile(0.5), h.Quantile(0.9), h.OnTimeShare());
        }).OrderBy(c2 => c2.Key).ThenBy(c2 => c2.Hour).ToList();
    }

    /// <summary>Median delay per stop from the raw 90-day table (stops with at least <paramref name="minN"/> observations).</summary>
    public async Task<IReadOnlyList<StopHeatDto>> StopHeatAsync(DateOnly from, DateOnly to, string? routeId, int minN = 5)
    {
        await using var c = await db.OpenConnectionAsync();
        var rows = await c.QueryAsync<StopHeatDto>("""
            with d as (
              select stop_id, count(*) as n, percentile_cont(0.5) within group (order by delay_s) as med
              from stop_delays
              where scheduled_at >= ((@from::date + time '00:00') at time zone 'America/Montreal')
                and scheduled_at <  ((@to::date + 1 + time '00:00') at time zone 'America/Montreal')
                and (@routeId::text is null or route_id = @routeId)
              group by stop_id having count(*) >= @minN
            )
            select d.stop_id as StopId, s.name as Name, st_y(s.geom::geometry) as Lat, st_x(s.geom::geometry) as Lon, d.n as N, d.med as MedianS
            from d join stops s on s.stop_id = d.stop_id join gtfs_feeds f on f.feed_id = s.feed_id and f.active
            """, new { from = from.ToDateTime(TimeOnly.MinValue), to = to.ToDateTime(TimeOnly.MinValue), routeId, minN });
        return rows.ToList();
    }

    public async Task<DataHealthDto> DataHealthAsync()
    {
        await using var c = await db.OpenConnectionAsync();
        var feeds = await c.QueryAsync<FeedHealthDto>("""
            select f.feed as Feed,
              (select extract(epoch from now() - max(started_at))::bigint from feed_polls p where p.feed = f.feed) as LastPollAgeS,
              (select extract(epoch from now() - max(started_at))::bigint from feed_polls p where p.feed = f.feed and error is null) as LastSuccessAgeS,
              (select count(*)::int from feed_polls p where p.feed = f.feed and started_at > now() - interval '1 hour') as PollsLastHour,
              (select count(*)::int from feed_polls p where p.feed = f.feed and started_at > now() - interval '1 hour' and error is not null) as ErrorsLastHour,
              (select entities from feed_polls p where p.feed = f.feed and error is null order by started_at desc limit 1) as LastEntities
            from (values ('vehicles'), ('trips')) f(feed)
            """);
        var perHour = await c.QueryAsync<HourCountDto>("""
            with h as (select generate_series(date_trunc('hour', now()) - interval '47 hours', date_trunc('hour', now()), interval '1 hour') as hour)
            select extract(epoch from h.hour)::bigint as Hour,
              (select coalesce(max(entities), 0)::bigint from feed_polls p where p.feed = 'vehicles' and p.error is null and p.started_at >= h.hour and p.started_at < h.hour + interval '1 hour') as Vehicles,
              (select count(*) from stop_delays d where d.scheduled_at >= h.hour and d.scheduled_at < h.hour + interval '1 hour') as Delays
            from h order by h.hour
            """);
        var gaps = await c.QueryAsync<GapDto>("""
            select feed as Feed, extract(epoch from started_at)::bigint as From, extract(epoch from ended_at)::bigint as To, reason as Reason
            from feed_gaps order by started_at desc limit 20
            """);
        var first = await c.ExecuteScalarAsync<long?>("select extract(epoch from min(started_at))::bigint from feed_polls where error is null");
        var delayRows = await c.ExecuteScalarAsync<long>("select count(*) from stop_delays");
        var version = await c.ExecuteScalarAsync<string?>("select feed_version from gtfs_feeds where active");
        return new DataHealthDto(feeds.ToList(), perHour.ToList(), gaps.ToList(), first, delayRows, version);
    }
}
