# STM Live

STM buses moving live on a map of Montréal, a heatmap of where and when they run late, and a "will my bus be late?" estimate built from history this project collects itself.

**Try it live:** https://transit.mathuverse.dev · Unofficial project, not affiliated with or endorsed by the STM.

![Live map of Montréal with STM buses as arrows coloured by delay](docs/live-map.jpg)

> **Status (2026-11-30):** everything below is built and deployed. Live data collection is **paused** for now, so the
> site plays a recorded 9-minute slice of the real STM feed (the banner says so). Heatmaps and predictions fill in once
> the collector runs again: hours are summarized 2 hours after they end, and the model needs 14 days of history.

## What it does

- **Live map** (MapLibre GL): every active bus as an arrow pointing where it is heading, coloured by its delay at the next stop. Click a bus for its route line, direction and next stops with predicted times. Filter by route. Positions are pushed over SignalR after every 30-second poll and animate between updates (no animation with reduced motion).
- **Delay heatmap**: route × hour of day for weekdays, Saturdays or Sundays (or one route as weekday × hour) over any date range, plus a map of stops coloured by median delay.
- **Will my bus be late?**: pick a route, stop, date and time to get the expected delay, the P10–P90 range and the chance of being on time (−1 to +5 min). The baseline is the historical median; a FastTree model is used only if it beats the baseline on a held-out week, and the page shows both errors.
- **Data health**: feed freshness, polls and errors in the last hour, positions per hour for 48 hours, and every outage longer than 90 seconds.

## Architecture

```mermaid
flowchart LR
  STM["STM GTFS-realtime v2<br/>vehicle positions + trip updates"] -->|every 30 s, apiKey header| Ingest
  ZIP["STM GTFS static zip<br/>(daily check)"] --> Ingest
  subgraph Homelab["Home demo server (OrbStack on a MacBook)"]
    Ingest["ingest worker (.NET 10)<br/>always on · egress network"] -->|COPY + pg_notify| PG[("Postgres 17 + PostGIS<br/>shared instance, DB transit")]
    PG -->|LISTEN positions| Web["web (ASP.NET Core + React)<br/>asleep behind Sablier"]
    Traefik["Traefik + Sablier"] --> Web
  end
  Browser["Visitor"] -->|Cloudflare Tunnel| Traefik
  Browser -->|vector tiles| OFM["OpenFreeMap"]
  Web -.->|SignalR snapshots| Browser
```

| Piece | What it does |
|---|---|
| `src/StmLive.Core` | GTFS static loader (streams CSV, binary `COPY`), GTFS-rt parsing from the official `.proto`, delay matching SQL, partitions/retention/aggregation, read queries, baseline + model |
| `src/StmLive.Ingest` | Background services: poller (backoff, `Retry-After`, gap log), daily GTFS refresh, maintenance every 10 min, nightly training. `/health`, `/metrics` (Prometheus) |
| `src/StmLive.Web` | Minimal API, SignalR hub, replay fallback, rate limiting, CSP/CORS limited to the portfolio |
| `web/` | React + TypeScript + Vite, MapLibre GL 6 |

Data kept (lean storage, ~1.5 GB flat once full): only the latest position of each bus (no GPS history), observed stop arrivals for 15 days (daily partitions), per-route hourly delay histograms forever, and only the schedule periods still running.

## Run locally

```bash
cp .env.example .env               # add your STM key (developer portal, GTFS-realtime API)
docker compose up -d db            # Postgres 17 + PostGIS (built from docker/postgis, arm64 and amd64)
dotnet run --project src/StmLive.Ingest   # loads the schedule (~8 M stop times), then polls
cd web && npm ci && npm run build && cd ..
dotnet run --project src/StmLive.Web      # http://localhost:8080
```

Without a key, run the web app alone: it plays the recorded fixture in `fixtures/replay`. Inspect a snapshot with `dotnet run --project src/StmLive.Ingest -- inspect fixtures/replay/<file>.pb.gz`; train the model by hand with `-- train`.

Optional self-hosted map tiles: install [go-pmtiles](https://github.com/protomaps/go-pmtiles) and run
`pmtiles extract https://build.protomaps.com/<YYYYMMDD>.pmtiles montreal.pmtiles --bbox=-74.10,45.35,-73.40,45.75 --maxzoom=15`,
then mount it at `/data/tiles/montreal.pmtiles` (or set `Tiles__Path`). The app switches to it automatically.

## Measured so far

All measured on 2026-11-30 (evening) on a MacBook with an Apple M4; the collector ran about 6.5 minutes on the homelab before being paused.

| What | Value | How |
|---|---|---|
| Buses in the vehicle feed | 369–378 (22:30–23:10) | `entities` in `feed_polls` |
| Feed sizes | vehicles ~33 KB, trip updates ~783 KB | average `bytes` in `feed_polls` |
| Poll time (fetch + store) | vehicles 117 ms, trip updates 551 ms average | `duration_ms` in `feed_polls`, homelab |
| Schedule loaded | 223,393 bus trips, 8,165,113 stop times | loader log, feed `20261029135439_26N` |
| `transit` database size | 838 MB with every schedule period loaded; expired periods (2.66 M of 8.17 M stop times) are now skipped | `pg_database_size`, stop_times by service end date |
| STM requests per day when running | 5,760 (limit 10,000) | 2 feeds × 2,880 polls |
| Web cold start (asleep → `/health` 200) | 6.5 s | `time curl` through Traefik + Sablier |
| Web memory after wake | 49 MB of 384 MB | `docker stats` |

No delay statistics or model accuracy are claimed yet: there isn't enough history.

## Design decisions

- [ADR 0001](docs/adr/0001-native-partitioning.md): native Postgres partitioning, not TimescaleDB.
- [ADR 0002](docs/adr/0002-map-tiles.md): OpenFreeMap by default, self-hosted PMTiles when present, never the OSM tile servers.
- [ADR 0003](docs/adr/0003-listen-notify.md): `LISTEN/NOTIFY` to push live positions.
- [ADR 0004](docs/adr/0004-delay-definition.md): what "delay" and "on time" mean here.
- [ADR 0005](docs/adr/0005-baseline-first.md): baseline first; the model has to earn its place.

Also: buses only (STM's realtime feed covers buses, and its terms say metro timetables are indicative and not for building metro schedule apps); schedule times use GTFS's "noon minus 12 h" rule so daylight-saving days are correct; all SQL uses parameters and ids are validated before they reach a query.

## How it's tested

`dotnet test` runs 21 tests (21 passing on 2026-11-30):

- Unit: CSV edge cases (quotes, BOM, blank lines), GTFS times past midnight and across the 1 November DST change, histogram bins matching SQL `width_bucket`, parsing of every recorded snapshot.
- Integration with Testcontainers, using the same Postgres + PostGIS build as production: delay matching on a hand-made trip (exact +120/+150/+180 s), vanished trips not recorded, the 9-minute replay against a trimmed schedule (plausible delays, no duplicate positions), partitions + retention + hourly histograms, heatmap medians, the baseline predictor, and a real FastTree training run.
- Manual: cold start through Sablier, public URL, no console errors.

Not done yet: Playwright end-to-end checks (planned: map shows buses from replay; prediction form returns a result).

## Known limitations

- Collection is paused, so heatmaps, stop map and predictions are empty or say "not enough history".
- Stop-level data covers only the last 15 days (to keep storage small); older periods exist only as route × hour histograms.
- "Observed arrival" is the last prediction before a stop drops out of the trip update, not a GPS-detected arrival (ADR 0004).
- Trip-update cancellations (about 100 trips a night) are skipped, not analysed.
- Holidays use their weekday's day type; `calendar_dates` is loaded but not used for day types yet.
- The replay fixture is 9 minutes recorded late in the evening, so the replayed map is lighter than at rush hour.

## What I'd do next

1. Resume collection and leave it for at least two weeks (the project's real "done" bar).
2. Playwright checks in CI, and an Uptime Kuma monitor plus a `make doctor` check for the ingest worker.
3. Record cancellations and short-turns; show them on the heatmap.
4. Weather as a model feature (needs a free API).

## Data and licences

Transit data © Société de transport de Montréal, [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/), from the STM developer portal. Map data © OpenStreetMap contributors, tiles from OpenFreeMap. Code: [MIT](LICENSE).
