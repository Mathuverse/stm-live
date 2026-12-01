import { useEffect, useState } from "react";
import { api, type DataHealth } from "./lib";

const ago = (s: number | null) => s == null ? "never" : s < 90 ? `${s} s ago` : s < 5400 ? `${Math.round(s / 60)} min ago` : s < 172800 ? `${Math.round(s / 3600)} h ago` : `${Math.round(s / 86400)} days ago`;
const when = (unix: number) => new Date(unix * 1000).toLocaleString("en-CA", { timeZone: "America/Montreal", dateStyle: "medium", timeStyle: "short" });

export default function Health() {
  const [h, setH] = useState<DataHealth | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const load = () => api<DataHealth>("/api/data-health").then(setH).catch((e) => setError(String(e)));
    load();
    const t = setInterval(load, 30_000);
    return () => clearInterval(t);
  }, []);
  const max = Math.max(1, ...(h?.perHour.map((p) => p.vehicles) ?? [1]));

  return (
    <div className="page">
      <section className="card glass">
        <h1>Data health</h1>
        <p className="lede">Is the collector keeping up? Feed freshness, records per hour and every outage longer than 90 seconds.</p>
      </section>
      {error && <div className="banner" role="alert">Could not load: {error}</div>}
      {h && (
        <>
          <section className="card glass">
            <table className="plain">
              <thead><tr><th>Feed</th><th>Last successful poll</th><th>Polls (last hour)</th><th>Errors (last hour)</th><th>Entities</th></tr></thead>
              <tbody>
                {h.feeds.map((f) => (
                  <tr key={f.feed}>
                    <td>{f.feed === "vehicles" ? "Vehicle positions" : "Trip updates"}</td>
                    <td>{ago(f.lastSuccessAgeS)}</td><td>{f.pollsLastHour}</td><td>{f.errorsLastHour}</td><td>{f.lastEntities ?? "–"}</td>
                  </tr>
                ))}
              </tbody>
            </table>
            <p className="note">Collecting since {h.firstDataAt ? when(h.firstDataAt) : "–"} · {h.delayRows.toLocaleString("en-CA")} stop arrivals recorded · schedule version {h.scheduleVersion ?? "none loaded"}</p>
          </section>
          <section className="card glass">
            <h2 style={{ fontSize: 20 }}>Buses in the feed per hour (last 48 h)</h2>
            <div className="bars" role="img" aria-label={`Buses in the feed per hour, peak ${max.toLocaleString("en-CA")}`}>
              {h.perHour.map((p) => (
                <div key={p.hour} className={p.vehicles === 0 ? "zero" : ""} style={{ height: `${Math.max(1, (p.vehicles / max) * 100)}%` }}
                  title={`${when(p.hour)}: up to ${p.vehicles.toLocaleString("en-CA")} buses, ${p.delays.toLocaleString("en-CA")} stop arrivals recorded`} />
              ))}
            </div>
            <p className="note">Red bars are hours with no successful poll. Only the latest position of each bus is kept, not its history.</p>
          </section>
          <section className="card glass">
            <h2 style={{ fontSize: 20 }}>Outages</h2>
            {h.gaps.length === 0 ? <p className="note">No gaps longer than 90 s recorded.</p> : (
              <table className="plain">
                <thead><tr><th>Feed</th><th>From</th><th>To</th><th>Reason</th></tr></thead>
                <tbody>{h.gaps.map((g, i) => <tr key={i}><td>{g.feed}</td><td>{when(g.from)}</td><td>{g.to ? when(g.to) : "ongoing"}</td><td>{g.reason}</td></tr>)}</tbody>
              </table>
            )}
          </section>
        </>
      )}
    </div>
  );
}
