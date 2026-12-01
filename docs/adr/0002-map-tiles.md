# 0002: Map tiles: OpenFreeMap by default, self-hosted PMTiles when present

**Status:** accepted · 2026-11-30

## Context
A public demo should not load tiles from the volunteer-run OpenStreetMap tile servers (their usage policy discourages it). Options: self-hosted PMTiles extract, a keyed free tier (MapTiler, Stadia), or OpenFreeMap (free, no key, run for public use).

## Decision
The front end asks `/api/config` which source to use. If the server has `montreal.pmtiles` (a Protomaps extract of Greater Montréal), it serves it with HTTP range requests and the map uses it. Otherwise the map uses OpenFreeMap's "positron" style.

## Consequences
- Works today with no account and no key. The web container needs no internet access: tiles load in the visitor's browser.
- Creating the PMTiles extract needs the `pmtiles` CLI; it's documented in the README and swapping is a file mount, no code change.
- CSP allows exactly `tiles.openfreemap.org` (and `protomaps.github.io` for fonts/sprites in PMTiles mode).
