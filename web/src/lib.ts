// Shared types, API calls and the delay colour scale.

export interface Route { id: string; shortName: string | null; longName: string | null; color: string | null; textColor: string | null }
export interface Vehicle { id: string; lat: number; lon: number; bearing: number | null; speed: number | null; routeId: string | null; tripId: string | null; delayS: number | null; ts: number; occupancy: number | null }
export interface Snapshot { mode: "live" | "replay" | "offline" | "starting"; ts: number; vehicles: Vehicle[]; note: string | null }
export interface NextStop { seq: number; stopId: string; name: string; scheduledAt: number; predictedAt: number | null; delayS: number | null }
export interface Trip { tripId: string; routeId: string; headsign: string | null; shapeGeoJson: string | null; nextStops: NextStop[] }
export interface Stop { id: string; code: string | null; name: string; lat: number; lon: number }
export interface HeatCell { key: string; hour: number; n: number; medianS: number | null; p90S: number | null; onTime: number | null }
export interface StopHeat { stopId: string; name: string; lat: number; lon: number; n: number; medianS: number }
export interface Evaluation { trainedAt: string | null; holdoutFrom: string | null; holdoutTo: string | null; trainRows: number | null; holdoutRows: number | null; maeModel: number | null; maeBaseline: number | null; beatsBaseline: boolean; dataDays: number; minDataDays: number; summary: string }
export interface Prediction { method: string; expectedS: number | null; p10S: number | null; p90S: number | null; onTimeProbability: number | null; n: number; explanation: string; evaluation: Evaluation | null }
export interface FeedHealth { feed: string; lastPollAgeS: number | null; lastSuccessAgeS: number | null; pollsLastHour: number; errorsLastHour: number; lastEntities: number | null }
export interface DataHealth { feeds: FeedHealth[]; perHour: { hour: number; positions: number; delays: number }[]; gaps: { feed: string; from: number; to: number | null; reason: string | null }[]; firstDataAt: number | null; delayRows: number; scheduleVersion: string | null }
export interface AppConfig { tiles: "pmtiles" | "openfreemap"; attribution: string }

export async function api<T>(path: string): Promise<T> {
  const res = await fetch(path, { headers: { Accept: "application/json" } });
  if (!res.ok) throw new Error(`${res.status} ${res.statusText}`);
  return res.json() as Promise<T>;
}

/** Delay buckets: same thresholds everywhere (on time = -1 min to +5 min, ADR 0004). */
export const scale = [
  { max: -60, label: "Early (>1 min)", css: "var(--early)", hex: "#2b63b8" },
  { max: 120, label: "On time", css: "var(--ontime)", hex: "#157a52" },
  { max: 300, label: "2–5 min late", css: "var(--slight)", hex: "#8a6300" },
  { max: 600, label: "5–10 min late", css: "var(--late)", hex: "#b8401f" },
  { max: Infinity, label: "10+ min late", css: "var(--verylate)", hex: "#9a1244" },
];
export const noDelayHex = "#7a756d";

export function delayHex(s: number | null | undefined): string {
  if (s == null) return noDelayHex;
  return scale.find((b) => s < b.max)!.hex;
}

export function fmtDelay(s: number | null | undefined): string {
  if (s == null) return "no data";
  const m = Math.round(s / 60);
  if (Math.abs(s) < 30) return "on time";
  return m === 0 ? `${s > 0 ? "+" : "−"}${Math.abs(Math.round(s))} s` : `${m > 0 ? "+" : "−"}${Math.abs(m)} min`;
}

export const fmtTime = (unix: number) =>
  new Date(unix * 1000).toLocaleTimeString("fr-CA", { hour: "2-digit", minute: "2-digit", timeZone: "America/Montreal" });

export const routeLabel = (r: Route) => `${r.shortName ?? r.id}${r.longName ? ` · ${r.longName}` : ""}`;

export const reducedMotion = () => window.matchMedia("(prefers-reduced-motion: reduce)").matches;

export function montrealToday(): string {
  return new Date().toLocaleDateString("en-CA", { timeZone: "America/Montreal" });
}

export function daysAgo(iso: string, n: number): string {
  const d = new Date(iso + "T12:00:00");
  d.setDate(d.getDate() - n);
  return d.toISOString().slice(0, 10);
}
