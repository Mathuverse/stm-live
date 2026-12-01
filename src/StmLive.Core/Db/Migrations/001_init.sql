-- STM Live schema. Times are timestamptz (UTC on disk); local-time logic uses America/Montreal.
create extension if not exists postgis;

-- ---------------------------------------------------------------------------
-- GTFS static, versioned by feed. Only the active feed is queried.
-- ---------------------------------------------------------------------------
create table gtfs_feeds (
  feed_id       int generated always as identity primary key,
  sha256        text not null unique,
  last_modified text,
  feed_version  text,
  start_date    date,
  end_date      date,
  loaded_at     timestamptz not null default now(),
  active        boolean not null default false
);
create unique index gtfs_feeds_one_active on gtfs_feeds (active) where active;

create table routes (
  feed_id    int  not null,
  route_id   text not null,
  short_name text,
  long_name  text,
  route_type int  not null,
  color      text,
  text_color text,
  primary key (feed_id, route_id)
);

create table stops (
  feed_id        int  not null,
  stop_id        text not null,
  code           text,
  name           text not null,
  geom           geography(Point, 4326) not null,
  location_type  smallint not null default 0,
  parent_station text,
  primary key (feed_id, stop_id)
);
create index stops_geom on stops using gist (geom);

create table trips (
  feed_id      int  not null,
  trip_id      text not null,
  route_id     text not null,
  service_id   text not null,
  headsign     text,
  direction_id smallint,
  shape_id     text,
  primary key (feed_id, trip_id)
);
create index trips_route on trips (feed_id, route_id);

-- 8M+ rows per feed: one list partition per feed, dropped when the feed is replaced.
create table stop_times (
  feed_id       int  not null,
  trip_id       text not null,
  stop_sequence int  not null,
  stop_id       text not null,
  arrival_s     int  not null,   -- seconds after local noon-minus-12h of the service day (can exceed 86400)
  departure_s   int  not null
) partition by list (feed_id);

create table shapes (
  feed_id  int  not null,
  shape_id text not null,
  geom     geography(LineString, 4326) not null,
  primary key (feed_id, shape_id)
);

create table calendar (
  feed_id    int  not null,
  service_id text not null,
  days       smallint not null,  -- bit 0 = Monday ... bit 6 = Sunday
  start_date date not null,
  end_date   date not null,
  primary key (feed_id, service_id)
);

create table calendar_dates (
  feed_id        int  not null,
  service_id     text not null,
  date           date not null,
  exception_type smallint not null,
  primary key (feed_id, service_id, date)
);

-- ---------------------------------------------------------------------------
-- Feed bookkeeping
-- ---------------------------------------------------------------------------
create table feed_polls (
  poll_id     bigint generated always as identity primary key,
  feed        text not null,              -- 'vehicles' | 'trips'
  started_at  timestamptz not null,
  header_ts   timestamptz,
  http_status int,
  entities    int,
  bytes       int,
  duration_ms int,
  error       text
);
create index feed_polls_feed_time on feed_polls (feed, started_at desc);

create table feed_gaps (
  gap_id     bigint generated always as identity primary key,
  feed       text not null,
  started_at timestamptz not null,
  ended_at   timestamptz,
  reason     text
);

-- ---------------------------------------------------------------------------
-- Realtime: raw positions (7 days), latest snapshot, trip predictions (working set)
-- ---------------------------------------------------------------------------
create table vehicle_positions (
  ts             timestamptz not null,
  vehicle_id     text not null,
  trip_id        text,
  route_id       text,
  start_date     date,
  lat            double precision not null,
  lon            double precision not null,
  bearing        real,
  speed          real,
  stop_sequence  int,
  current_status smallint,
  occupancy      smallint,
  poll_id        bigint
) partition by range (ts);

create table vehicle_latest (
  vehicle_id     text primary key,
  ts             timestamptz not null,
  trip_id        text,
  route_id       text,
  start_date     date,
  lat            double precision not null,
  lon            double precision not null,
  bearing        real,
  speed          real,
  stop_sequence  int,
  current_status smallint,
  occupancy      smallint,
  delay_s        int,
  poll_id        bigint
);

-- Working state only: rebuilt from the next poll if lost, so unlogged.
create unlogged table trip_predictions (
  trip_id       text not null,
  start_date    date not null,
  stop_sequence int  not null,
  stop_id       text,
  route_id      text,
  predicted_at  timestamptz,       -- predicted arrival (or departure) time from the feed
  delay_s       int,               -- delay from the feed, when it gives one
  seen_at       timestamptz not null,
  primary key (trip_id, start_date, stop_sequence)
);

-- Observed arrival delay per stop: the last prediction before the stop dropped out of
-- the trip update (the bus passed it). 90 days, daily partitions.
create table stop_delays (
  scheduled_at  timestamptz not null,
  trip_id       text not null,
  start_date    date not null,
  route_id      text not null,
  stop_id       text not null,
  stop_sequence int  not null,
  observed_at   timestamptz not null,
  delay_s       int  not null,
  recorded_at   timestamptz not null default now()
) partition by range (scheduled_at);

-- ---------------------------------------------------------------------------
-- Aggregates kept forever: per route and hour, a delay histogram.
-- Bins: width_bucket(delay_s, -300, 1800, 35) -> 0 (< -5 min), 1..35 (1-minute bins), 36 (>= 30 min).
-- Stored 1-based in an int[37], so histograms can be summed exactly over any range.
-- ---------------------------------------------------------------------------
create table route_hourly (
  hour_start timestamptz not null,
  route_id   text not null,
  n          int  not null,
  hist       int[] not null,
  primary key (hour_start, route_id)
);

create table job_state (
  name       text primary key,
  done_until timestamptz not null
);

-- ---------------------------------------------------------------------------
-- Prediction models
-- ---------------------------------------------------------------------------
create table models (
  model_id      bigint generated always as identity primary key,
  kind          text not null,           -- 'fasttree'
  trained_at    timestamptz not null default now(),
  train_from    timestamptz,
  holdout_from  timestamptz,
  holdout_to    timestamptz,
  train_rows    int,
  holdout_rows  int,
  mae_model     double precision,
  mae_baseline  double precision,
  residual_p10  double precision,
  residual_p90  double precision,
  beats_baseline boolean not null default false,
  active        boolean not null default false,
  notes         text,
  data          bytea
);
