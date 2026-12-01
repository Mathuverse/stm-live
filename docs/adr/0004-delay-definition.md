# 0004: What "delay" and "on time" mean

**Status:** accepted · 2026-11-30

## Context
STM's trip updates give predicted arrival times per stop (no `delay` field, checked on the live feed), plus a stop sequence. There is no explicit "the bus arrived" event.

## Decision
- **Observed arrival** at a stop = the last predicted arrival time before that stop drops out of its trip's update (the bus passed it), or, if the whole trip disappears for over 2 minutes, its last prediction when that time is not in the future. Future predictions of vanished trips (cancellations, short-turns) are dropped, not recorded.
- **Scheduled arrival** = GTFS `arrival_time` on the service day, using the spec's "noon minus 12 h" rule so DST days are right.
- **Delay** = observed − scheduled. Values beyond ±3 h are treated as matching errors and discarded.
- **On time** = no more than 1 minute early and less than 5 minutes late (the map's "on time" colour band is narrower, −1 to +2 min, to make small delays visible).

## Consequences
- The definition depends on STM's prediction quality just before the stop, not on GPS geofencing. It is consistent and cheap; a GPS-based check is listed as future work.
- All thresholds are in one place (`DelayHistogram`, `lib.ts`) and tested.
