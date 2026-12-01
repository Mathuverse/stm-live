import { useEffect, useMemo, useRef, useState } from "react";
import * as maplibregl from "maplibre-gl";
import type { GeoJSONSource } from "maplibre-gl";
import { api, daysAgo, delayHex, fmtDelay, montrealToday, routeLabel, scale, type AppConfig, type HeatCell, type Route, type StopHeat } from "./lib";
import { baseStyle, MONTREAL } from "./map";

const DAYS = ["", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
const HOURS = Array.from({ length: 24 }, (_, h) => h);

export default function Heatmap({ config, routes }: { config: AppConfig; routes: Route[] }) {
  const today = montrealToday();
  const [from, setFrom] = useState(daysAgo(today, 27));
  const [to, setTo] = useState(today);
  const [days, setDays] = useState("weekday");
  const [route, setRoute] = useState("");
  const [cells, setCells] = useState<HeatCell[] | null>(null);
  const [stops, setStops] = useState<StopHeat[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const routeById = useMemo(() => new Map(routes.map((r) => [r.id, r])), [routes]);

  useEffect(() => {
    setError(null);
    const q = new URLSearchParams({ from, to, days, ...(route ? { route } : {}) });
    api<HeatCell[]>(`/api/heatmap?${q}`).then(setCells).catch((e) => setError(String(e)));
    api<StopHeat[]>(`/api/stops/heat?${new URLSearchParams({ from, to, ...(route ? { route } : {}) })}`).then(setStops).catch(() => setStops([]));
  }, [from, to, days, route]);

  // Rows: routes (sorted by route order) or, for one route, weekdays.
  const rows = useMemo(() => {
    if (!cells) return [];
    const keys = [...new Set(cells.map((c) => c.key))];
    if (route) return keys.sort((a, b) => +a - +b).map((k) => ({ key: k, label: DAYS[+k] }));
    const order = new Map(routes.map((r, i) => [r.id, i]));
    return keys.sort((a, b) => (order.get(a) ?? 1e9) - (order.get(b) ?? 1e9)).map((k) => ({ key: k, label: routeById.get(k)?.shortName ?? k }));
  }, [cells, route, routes, routeById]);
  const byKey = useMemo(() => new Map(cells?.map((c) => [`${c.key}|${c.hour}`, c]) ?? []), [cells]);

  return (
    <div className="page">
      <section className="card glass">
        <h1>Where and when buses run late</h1>
        <p className="lede">Median arrival delay by hour of day, from stop arrivals this site has recorded itself. A cell needs at least 20 arrivals to be coloured.</p>
        <div className="controls" style={{ marginTop: 14 }}>
          <label>From<input type="date" value={from} max={to} onChange={(e) => setFrom(e.target.value)} /></label>
          <label>To<input type="date" value={to} min={from} max={today} onChange={(e) => setTo(e.target.value)} /></label>
          <label>Days
            <select value={days} onChange={(e) => setDays(e.target.value)} disabled={!!route}>
              <option value="weekday">Weekdays</option><option value="saturday">Saturdays</option><option value="sunday">Sundays</option><option value="all">All days</option>
            </select>
          </label>
          <label>Route
            <select value={route} onChange={(e) => setRoute(e.target.value)}>
              <option value="">All routes (route × hour)</option>
              {routes.map((r) => <option key={r.id} value={r.id}>{routeLabel(r)}</option>)}
            </select>
          </label>
          <div className="scale" aria-hidden="true">early <b /> 10+ min late</div>
        </div>
      </section>

      {error && <div className="banner" role="alert">Could not load the heatmap: {error}</div>}
      {cells && cells.length === 0 && (
        <div className="empty">No hourly delay data in this range yet. Hours are summarized two hours after they end, once the data collector has been running.</div>
      )}
      {cells && cells.length > 0 && (
        <div className="grid" role="region" aria-label="Delay heatmap" tabIndex={0}>
          <table>
            <thead><tr><th className="row" scope="col">{route ? "Day" : "Route"}</th>{HOURS.map((h) => <th key={h} scope="col">{h}</th>)}</tr></thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.key}>
                  <th className="row" scope="row">{r.label}</th>
                  {HOURS.map((h) => {
                    const c = byKey.get(`${r.key}|${h}`);
                    const ok = c && c.n >= 20 && c.medianS != null;
                    return (
                      <td key={h} style={{ background: ok ? delayHex(c!.medianS) : "transparent", opacity: ok ? 0.9 : 1 }}
                        title={c ? `${r.label}, ${h}:00 · median ${fmtDelay(c.medianS)} · 90% within ${fmtDelay(c.p90S)} · on time ${Math.round((c.onTime ?? 0) * 100)}% · ${c.n} arrivals` : `${r.label}, ${h}:00 · no data`} />
                    );
                  })}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      <section className="card glass">
        <h2 style={{ fontSize: 20 }}>Stops by median delay</h2>
        <p className="lede">Each dot is a stop with at least 5 recorded arrivals in the range (last 90 days at most).</p>
        <StopMap config={config} stops={stops ?? []} />
        <div className="legend" style={{ marginTop: 8 }}>{scale.map((b) => <span key={b.label}><i style={{ background: b.hex }} />{b.label}</span>)}</div>
      </section>
    </div>
  );
}

function StopMap({ config, stops }: { config: AppConfig; stops: StopHeat[] }) {
  const el = useRef<HTMLDivElement>(null);
  const map = useRef<maplibregl.Map | null>(null);
  const [ready, setReady] = useState(false);
  useEffect(() => {
    const m = new maplibregl.Map({ container: el.current!, style: baseStyle(config), center: MONTREAL, zoom: 10, attributionControl: { compact: true } });
    map.current = m;
    m.on("load", () => {
      m.addSource("stops", { type: "geojson", data: { type: "FeatureCollection", features: [] } });
      m.addLayer({
        id: "stops", type: "circle", source: "stops",
        paint: {
          "circle-radius": ["interpolate", ["linear"], ["get", "n"], 5, 3, 200, 8],
          "circle-color": ["step", ["get", "med"], scale[0].hex, -60, scale[1].hex, 120, scale[2].hex, 300, scale[3].hex, 600, scale[4].hex],
          "circle-opacity": 0.8, "circle-stroke-color": "#fff", "circle-stroke-width": 1,
        },
      });
      const popup = new maplibregl.Popup({ closeButton: false });
      m.on("mousemove", "stops", (e: maplibregl.MapLayerMouseEvent) => {
        const p = e.features?.[0]?.properties;
        if (p) popup.setLngLat(e.lngLat).setText(`${p.name}: median ${fmtDelay(p.med)} (${p.n} arrivals)`).addTo(m);
      });
      m.on("mouseleave", "stops", () => popup.remove());
      setReady(true);
    });
    return () => m.remove();
  }, [config]);
  useEffect(() => {
    if (!ready) return;
    (map.current?.getSource("stops") as GeoJSONSource | undefined)?.setData({
      type: "FeatureCollection",
      features: stops.map((s) => ({ type: "Feature", geometry: { type: "Point", coordinates: [s.lon, s.lat] }, properties: { name: s.name, n: s.n, med: s.medianS } })),
    });
  }, [stops, ready]);
  return <div ref={el} className="minimap" role="region" aria-label={`Map of ${stops.length} stops coloured by median delay`} />;
}
