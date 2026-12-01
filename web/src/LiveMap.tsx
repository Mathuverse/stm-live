import { useEffect, useMemo, useRef, useState } from "react";
import type { FeatureCollection } from "geojson";
import * as maplibregl from "maplibre-gl";
import type { GeoJSONSource } from "maplibre-gl";
import "maplibre-gl/dist/maplibre-gl.css";
import { HubConnectionBuilder, LogLevel } from "@microsoft/signalr";
import { api, delayHex, fmtDelay, fmtTime, reducedMotion, routeLabel, scale, type AppConfig, type Route, type Snapshot, type Trip, type Vehicle } from "./lib";
import { addArrowImage, baseStyle, MONTREAL } from "./map";

type Props = { config: AppConfig; routes: Route[]; onSnapshot: (s: Snapshot) => void };

const toFeatures = (vs: Vehicle[], pos: Map<string, [number, number]>): FeatureCollection => ({
  type: "FeatureCollection",
  features: vs.map((v) => ({
    type: "Feature",
    id: v.id,
    geometry: { type: "Point", coordinates: pos.get(v.id) ?? [v.lon, v.lat] },
    properties: { id: v.id, routeId: v.routeId ?? "", delay: v.delayS ?? -99999, hasDelay: v.delayS != null, bearing: v.bearing ?? 0, hasBearing: v.bearing != null },
  })),
});

export default function LiveMap({ config, routes, onSnapshot }: Props) {
  const el = useRef<HTMLDivElement>(null);
  const mapRef = useRef<maplibregl.Map | null>(null);
  const vehiclesRef = useRef<Vehicle[]>([]);
  const posRef = useRef(new Map<string, [number, number]>());
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null);
  const [route, setRoute] = useState("");
  const [selected, setSelected] = useState<Vehicle | null>(null);
  const [trip, setTrip] = useState<Trip | null>(null);
  const routeById = useMemo(() => new Map(routes.map((r) => [r.id, r])), [routes]);

  // Map setup
  useEffect(() => {
    const map = new maplibregl.Map({
      container: el.current!, style: baseStyle(config), center: MONTREAL, zoom: 11, maxBounds: [[-74.6, 45.1], [-72.9, 46.0]],
      attributionControl: { compact: true },
    });
    mapRef.current = map;
    map.on("error", (e) => console.warn("Map:", e.error?.message ?? e));
    map.addControl(new maplibregl.NavigationControl({ showCompass: true }), "bottom-right");
    map.on("load", () => {
      addArrowImage(map);
      map.addSource("shape", { type: "geojson", data: { type: "FeatureCollection", features: [] } });
      map.addLayer({ id: "shape", type: "line", source: "shape", paint: { "line-color": "#111", "line-width": 3, "line-opacity": 0.55 } });
      map.addSource("vehicles", { type: "geojson", data: toFeatures([], posRef.current) });
      const color: maplibregl.ExpressionSpecification = ["case", ["!", ["get", "hasDelay"]], "#7a756d",
        ["step", ["get", "delay"], scale[0].hex, -60, scale[1].hex, 120, scale[2].hex, 300, scale[3].hex, 600, scale[4].hex]];
      map.addLayer({ id: "halo", type: "circle", source: "vehicles", paint: { "circle-radius": ["interpolate", ["linear"], ["zoom"], 10, 5, 15, 11], "circle-color": "#fff", "circle-opacity": 0.85 } });
      map.addLayer({
        id: "arrows", type: "symbol", source: "vehicles", filter: ["get", "hasBearing"],
        layout: { "icon-image": "bus-arrow", "icon-size": ["interpolate", ["linear"], ["zoom"], 10, 0.55, 15, 1.1], "icon-rotate": ["get", "bearing"], "icon-rotation-alignment": "map", "icon-allow-overlap": true, "icon-ignore-placement": true },
        paint: { "icon-color": color },
      });
      map.addLayer({ id: "dots", type: "circle", source: "vehicles", filter: ["!", ["get", "hasBearing"]], paint: { "circle-radius": ["interpolate", ["linear"], ["zoom"], 10, 3, 15, 7], "circle-color": color } });
      for (const layer of ["arrows", "dots", "halo"]) {
        map.on("click", layer, (e: maplibregl.MapLayerMouseEvent) => {
          const id = e.features?.[0]?.properties?.id as string | undefined;
          const v = vehiclesRef.current.find((x) => x.id === id);
          if (v) setSelected(v);
        });
        map.on("mouseenter", layer, () => (map.getCanvas().style.cursor = "pointer"));
        map.on("mouseleave", layer, () => (map.getCanvas().style.cursor = ""));
      }
      if (vehiclesRef.current.length) render(vehiclesRef.current, false);
    });
    return () => map.remove();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [config]);

  // Smoothly move buses from their previous positions to the new ones (instant with reduced motion).
  const animRef = useRef(0);
  function render(vs: Vehicle[], animate: boolean) {
    const map = mapRef.current;
    const src = map?.getSource("vehicles") as GeoJSONSource | undefined;
    if (!map || !src) return;
    cancelAnimationFrame(animRef.current);
    const from = new Map(posRef.current);
    const to = new Map(vs.map((v) => [v.id, [v.lon, v.lat] as [number, number]]));
    if (!animate || reducedMotion()) {
      posRef.current = to;
      src.setData(toFeatures(vs, to));
      return;
    }
    const t0 = performance.now(), dur = 1500;
    const step = (now: number) => {
      const k = Math.min(1, (now - t0) / dur), e = 1 - (1 - k) ** 3;
      const cur = new Map<string, [number, number]>();
      for (const [id, b] of to) {
        const a = from.get(id) ?? b;
        cur.set(id, [a[0] + (b[0] - a[0]) * e, a[1] + (b[1] - a[1]) * e]);
      }
      posRef.current = cur;
      src.setData(toFeatures(vs, cur));
      if (k < 1) animRef.current = requestAnimationFrame(step);
    };
    animRef.current = requestAnimationFrame(step);
  }

  // Live data: first snapshot over HTTP, then SignalR pushes after every poll.
  useEffect(() => {
    const apply = (s: Snapshot) => {
      const filtered = s.vehicles;
      vehiclesRef.current = filtered;
      setSnapshot(s);
      onSnapshot(s);
      render(filtered, true);
    };
    api<Snapshot>("/api/vehicles").then(apply).catch(() => undefined);
    const conn = new HubConnectionBuilder().withUrl("/hubs/vehicles").withAutomaticReconnect().configureLogging(LogLevel.Warning).build();
    conn.on("snapshot", apply);
    conn.start().catch(() => undefined);
    return () => { void conn.stop(); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // Route filter
  useEffect(() => {
    const map = mapRef.current;
    if (!map?.isStyleLoaded() || !map.getLayer("arrows")) return;
    const byRoute: maplibregl.FilterSpecification | null = route ? ["==", ["get", "routeId"], route] : null;
    map.setFilter("arrows", byRoute ? ["all", ["get", "hasBearing"], byRoute] : ["get", "hasBearing"]);
    map.setFilter("dots", byRoute ? ["all", ["!", ["get", "hasBearing"]], byRoute] : ["!", ["get", "hasBearing"]]);
    map.setFilter("halo", byRoute);
  }, [route, snapshot]);

  // Selected bus: trip details and its route line
  useEffect(() => {
    const map = mapRef.current;
    const src = map?.getSource("shape") as GeoJSONSource | undefined;
    setTrip(null);
    if (!selected?.tripId) { src?.setData({ type: "FeatureCollection", features: [] }); return; }
    let live = true;
    api<Trip>(`/api/trips/${encodeURIComponent(selected.tripId)}`).then((t) => {
      if (!live) return;
      setTrip(t);
      if (t.shapeGeoJson) src?.setData({ type: "Feature", geometry: JSON.parse(t.shapeGeoJson), properties: {} });
    }).catch(() => undefined);
    return () => { live = false; };
  }, [selected?.tripId]);

  const visible = snapshot?.vehicles.filter((v) => !route || v.routeId === route).length ?? 0;
  const current = selected ? vehiclesRef.current.find((v) => v.id === selected.id) ?? selected : null;
  const r = current?.routeId ? routeById.get(current.routeId) : undefined;

  return (
    <div className="mapwrap">
      <div ref={el} className="map" role="region" aria-label="Map of Montréal with live STM bus positions" />
      <div className="overlay">
        <div className="card glass" style={{ padding: 14 }}>
          <label className="note" style={{ display: "grid", gap: 4 }}>
            Route
            <select value={route} onChange={(e) => { setRoute(e.target.value); setSelected(null); }}>
              <option value="">All routes</option>
              {routes.map((x) => <option key={x.id} value={x.id}>{routeLabel(x)}</option>)}
            </select>
          </label>
          <p className="note" style={{ margin: "8px 0 6px" }} aria-live="polite">{visible} buses shown{snapshot ? ` · updated ${fmtTime(snapshot.ts)}` : ""}</p>
          <div className="legend">
            {scale.map((b) => <span key={b.label}><i style={{ background: b.hex }} />{b.label}</span>)}
            <span><i style={{ background: "#7a756d" }} />No prediction</span>
          </div>
        </div>
        {snapshot?.note && <div className="banner" role="status">{snapshot.note}</div>}
      </div>
      {current && (
        <aside className="panel glass" aria-label="Selected bus">
          <button className="x" onClick={() => setSelected(null)} aria-label="Close">×</button>
          <p className="note" style={{ margin: 0 }}>Bus {current.id}</p>
          <h3>{r ? routeLabel(r) : `Route ${current.routeId ?? "?"}`}</h3>
          {trip?.headsign && <p className="note" style={{ margin: "2px 0 8px" }}>Towards {trip.headsign}</p>}
          <p style={{ margin: "6px 0" }}>
            Current delay: <span className="chip" style={{ background: delayHex(current.delayS) }}>{fmtDelay(current.delayS)}</span>
          </p>
          {trip ? (
            trip.nextStops.length ? (
              <ul className="stops" aria-label="Next stops">
                {trip.nextStops.map((s) => (
                  <li key={s.seq}>
                    <span>{s.name}</span>
                    <span style={{ whiteSpace: "nowrap" }}>{fmtTime(s.predictedAt ?? s.scheduledAt)} <span className="chip" style={{ background: delayHex(s.delayS) }}>{s.predictedAt ? fmtDelay(s.delayS) : "sched."}</span></span>
                  </li>
                ))}
              </ul>
            ) : <p className="note">No upcoming stops (end of trip).</p>
          ) : current.tripId ? <p className="note">Loading next stops…</p> : <p className="note">No trip attached to this bus.</p>}
        </aside>
      )}
    </div>
  );
}

