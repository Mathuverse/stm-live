# 0001: Native Postgres partitioning, not TimescaleDB

**Status:** accepted · 2026-11-30

## Context
Stop arrivals (~600,000 scheduled per weekday) are kept 15 days. (Raw GPS positions were kept 7 days at first; since 2026-11-30 only the latest position per bus is stored, to keep the footprint small.) Old data has to go away cheaply, and queries filter by time. The homelab runs one shared Postgres 17 instance (pgvector + PostGIS) for every project.

## Decision
Use declarative range partitioning by UTC day for `stop_delays`. The worker creates partitions a few days ahead and drops whole expired partitions every 10 minutes. Aggregates (`route_hourly`) are plain tables kept forever.

## Consequences
- Retention is a `DROP TABLE` per day, no bulk `DELETE`, no vacuum debt.
- No new extension in the shared image: TimescaleDB would have to be added to the homelab's Postgres build for one project and would affect every database there.
- We maintain partition creation ourselves (about 40 lines, covered by tests). Hypertable features like continuous aggregates are replaced by our own hourly histogram job.
