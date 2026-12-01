import { useEffect, useState } from "react";
import { api, delayHex, fmtDelay, montrealToday, routeLabel, type Evaluation, type Prediction, type Route, type Stop } from "./lib";

export default function Predict({ routes }: { routes: Route[] }) {
  const [route, setRoute] = useState("");
  const [stops, setStops] = useState<Stop[]>([]);
  const [stop, setStop] = useState("");
  const [date, setDate] = useState(montrealToday());
  const [time, setTime] = useState(() => new Date().toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit", timeZone: "America/Montreal" }));
  const [result, setResult] = useState<Prediction | null>(null);
  const [evaluation, setEvaluation] = useState<Evaluation | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => { api<Evaluation>("/api/evaluation").then(setEvaluation).catch(() => undefined); }, []);
  useEffect(() => {
    setStops([]); setStop(""); setResult(null);
    if (route) api<Stop[]>(`/api/routes/${encodeURIComponent(route)}/stops`).then(setStops).catch(() => setStops([]));
  }, [route]);

  async function run(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true); setError(null);
    try {
      const r = await api<Prediction>(`/api/predict?${new URLSearchParams({ route, stop, date, time })}`);
      setResult(r);
      if (r.evaluation) setEvaluation(r.evaluation);
    } catch (err) { setError(String(err)); } finally { setBusy(false); }
  }

  const ev = evaluation;
  return (
    <div className="page">
      <section className="card glass">
        <h1>Will my bus be late?</h1>
        <p className="lede">Expected arrival delay at a stop, from history this site recorded. The baseline is the historical median for that route, stop, hour and day type; a machine-learning model is used only if it beats the baseline on a held-out week.</p>
        <form className="controls" style={{ marginTop: 14 }} onSubmit={run}>
          <label>Route
            <select required value={route} onChange={(e) => setRoute(e.target.value)}>
              <option value="">Choose a route</option>
              {routes.map((r) => <option key={r.id} value={r.id}>{routeLabel(r)}</option>)}
            </select>
          </label>
          <label>Stop
            <select required value={stop} onChange={(e) => setStop(e.target.value)} disabled={!stops.length}>
              <option value="">{route ? (stops.length ? "Choose a stop" : "Loading…") : "Pick a route first"}</option>
              {stops.map((s) => <option key={s.id} value={s.id}>{s.name}{s.code ? ` (${s.code})` : ""}</option>)}
            </select>
          </label>
          <label>Date<input type="date" required value={date} onChange={(e) => setDate(e.target.value)} /></label>
          <label>Time<input type="time" required value={time} onChange={(e) => setTime(e.target.value)} /></label>
          <button className="btn" disabled={!route || !stop || busy}>{busy ? "Estimating…" : "Estimate"}</button>
        </form>
      </section>

      {error && <div className="banner" role="alert">Could not estimate: {error}</div>}
      {result && (
        <section aria-live="polite" className="card glass">
          {result.method === "none" ? (
            <div className="empty">{result.explanation}</div>
          ) : (
            <>
              <div className="result">
                <div className="stat glass"><b style={{ color: delayHex(result.expectedS) }}>{fmtDelay(result.expectedS)}</b><span>expected delay</span></div>
                <div className="stat glass"><b>{fmtDelay(result.p10S)} to {fmtDelay(result.p90S)}</b><span>8 times out of 10 (P10–P90)</span></div>
                <div className="stat glass"><b>{result.onTimeProbability == null ? "–" : `${Math.round(result.onTimeProbability * 100)}%`}</b><span>chance on time (−1 to +5 min)</span></div>
                <div className="stat glass"><b>{result.n.toLocaleString("en-CA")}</b><span>past arrivals behind this</span></div>
              </div>
              <p className="note" style={{ marginBottom: 0 }}>Method: <strong>{result.method}</strong>. {result.explanation}</p>
            </>
          )}
        </section>
      )}

      <section className="card glass">
        <h2 style={{ fontSize: 20 }}>How accurate is it?</h2>
        {ev ? (
          <>
            <p className="lede">{ev.summary}</p>
            {ev.maeModel != null && (
              <table className="plain" style={{ marginTop: 10 }}>
                <thead><tr><th>Method</th><th>Mean absolute error on the hold-out week</th></tr></thead>
                <tbody>
                  <tr><td>Baseline (historical median)</td><td>{Math.round(ev.maeBaseline!)} s</td></tr>
                  <tr><td>FastTree model</td><td>{Math.round(ev.maeModel)} s {ev.beatsBaseline ? "(used)" : "(not used: worse than baseline)"}</td></tr>
                </tbody>
              </table>
            )}
            <p className="note">History collected: {ev.dataDays.toFixed(1)} days. Evaluation needs {ev.minDataDays} days: the most recent week is held out and never used for training.
              {ev.holdoutFrom && ` Hold-out: ${ev.holdoutFrom.slice(0, 10)} to ${ev.holdoutTo?.slice(0, 10)}, ${ev.holdoutRows?.toLocaleString("en-CA")} arrivals.`}</p>
          </>
        ) : <p className="note">Loading…</p>}
      </section>
    </div>
  );
}
