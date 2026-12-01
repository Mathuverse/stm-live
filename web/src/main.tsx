import { StrictMode, useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import "./styles.css";
import { api, type AppConfig, type Route, type Snapshot } from "./lib";
import LiveMap from "./LiveMap";
import Heatmap from "./Heatmap";
import Predict from "./Predict";
import Health from "./Health";

const PAGES = [
  { hash: "#/", label: "Live map" },
  { hash: "#/heatmap", label: "Heatmap" },
  { hash: "#/predict", label: "Will my bus be late?" },
  { hash: "#/health", label: "Data health" },
];

function useHash() {
  const [hash, setHash] = useState(location.hash || "#/");
  useEffect(() => {
    const on = () => setHash(location.hash || "#/");
    addEventListener("hashchange", on);
    return () => removeEventListener("hashchange", on);
  }, []);
  return hash;
}

function App() {
  const hash = useHash();
  const [config, setConfig] = useState<AppConfig | null>(null);
  const [routes, setRoutes] = useState<Route[]>([]);
  const [mode, setMode] = useState<Snapshot["mode"]>("starting");
  useEffect(() => {
    api<AppConfig>("/api/config").then(setConfig).catch(() => setConfig({ tiles: "openfreemap", attribution: "© STM (CC BY 4.0)" }));
    api<Route[]>("/api/routes").then(setRoutes).catch(() => setRoutes([]));
    // Feed status for the header on every page (the map page also updates it on each push).
    const poll = () => api<Snapshot>("/api/vehicles").then((s) => setMode(s.mode)).catch(() => setMode("offline"));
    void poll();
    const t = setInterval(poll, 60_000);
    return () => clearInterval(t);
  }, []);
  const page = PAGES.find((p) => p.hash === hash) ?? PAGES[0];
  useEffect(() => { document.title = `${page.label} · STM Live`; }, [page]);

  return (
    <div className="app">
      <header className="top">
        <a className="brand" href="#/"><i aria-hidden="true" />STM Live</a>
        <nav className="tabs glass" aria-label="Pages">
          {PAGES.map((p) => <a key={p.hash} href={p.hash} aria-current={p === page ? "page" : undefined}>{p.label}</a>)}
        </nav>
        <span className="status" role="status">
          <span className={`dot ${mode === "live" ? "" : mode === "replay" ? "replay" : "offline"}`} aria-hidden="true" />
          {mode === "live" ? "Live STM feed" : mode === "replay" ? "Recorded replay (live feed paused)" : mode === "starting" ? "Connecting…" : "Feed offline"}
        </span>
      </header>
      <main>
        {config && page.hash === "#/" && <LiveMap config={config} routes={routes} onSnapshot={(s) => setMode(s.mode)} />}
        {config && page.hash === "#/heatmap" && <Heatmap config={config} routes={routes} />}
        {page.hash === "#/predict" && <Predict routes={routes} />}
        {page.hash === "#/health" && <Health />}
      </main>
      <footer className="attr">
        <span>Transit data © STM, <a href="https://creativecommons.org/licenses/by/4.0/deed.fr">CC BY 4.0</a></span>
        <span>Unofficial project, not affiliated with or endorsed by the STM</span>
        <span>Map © OpenStreetMap contributors</span>
        <a href="https://github.com/Mathuverse/stm-live">Source on GitHub</a>
      </footer>
    </div>
  );
}

createRoot(document.getElementById("root")!).render(<StrictMode><App /></StrictMode>);
