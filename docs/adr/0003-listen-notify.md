# 0003: LISTEN/NOTIFY to push live positions

**Status:** accepted · 2026-11-30

## Context
The ingest worker is always on; the web app sleeps behind Sablier and wakes on demand. The web app has to push new positions to browsers right after each poll, without polling the database itself or adding a message broker to a 6 GB homelab.

## Decision
After each vehicle poll the worker runs `pg_notify('positions', poll_id)` in the same transaction. The web app holds one connection with `LISTEN positions`; on a notification (or every 30 s) it reads `vehicle_latest` and broadcasts one snapshot to all SignalR clients. If nothing is newer than 5 minutes, it switches to replay mode and plays the recorded fixture.

## Consequences
- No extra infrastructure; notifications are delivered only after commit, so clients never see half-written polls.
- Notifications are lost while the web app sleeps, which is fine: it reads the latest snapshot when it wakes.
- One snapshot per poll for all clients, so load does not grow with the number of viewers.
