-- Lean storage (2026-11-30): keep only what the features need.
-- * No raw GPS history: the live map uses vehicle_latest, nothing reads old positions.
-- * stop_delays: observed_at is scheduled_at + delay_s, recorded_at was bookkeeping. Retention drops to 15 days
--   (enough for the 14-day model evaluation); route_hourly keeps the long-term picture.
drop table if exists vehicle_positions cascade;
alter table stop_delays drop column if exists observed_at, drop column if exists recorded_at;
