# 0005: Baseline first; the model has to earn its place

**Status:** accepted · 2026-11-30

## Context
"Will my bus be late?" invites a machine-learning model, but a model that is worse than "what usually happens" is worse than useless, and an unchecked accuracy claim would mislead.

## Decision
- The **baseline** is the historical median for route × stop × hour × day type (weekday, Saturday, Sunday), with P10/P90 and the on-time share from the same bucket. With fewer than 10 arrivals at that stop it falls back to route-level history and says so.
- Nightly, once 14 days exist (stop arrivals are kept 15 days), an ML.NET **FastTree** regressor trains on everything except the most recent week (features: route, day type, hour, stop sequence, route-hour median, stop baseline). Both are scored on the held-out week by mean absolute error and stored.
- The API uses the model only if its MAE is lower than the baseline's. The page shows both numbers either way.

## Consequences
- Until two weeks of data exist, the page says so instead of showing a number.
- Training reads at most 300,000 rows to stay inside the worker's 256 MB limit; peak memory still has to be measured on real data.
- Weather is left out until a free weather API is chosen.
