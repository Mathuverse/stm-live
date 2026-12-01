import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// Build straight into the ASP.NET app's wwwroot; in dev, proxy API and SignalR to it.
export default defineConfig({
  plugins: [react()],
  build: { outDir: "../src/StmLive.Web/wwwroot", emptyOutDir: true, chunkSizeWarningLimit: 1500 },
  server: {
    proxy: {
      "/api": "http://localhost:8080",
      "/tiles": "http://localhost:8080",
      "/hubs": { target: "http://localhost:8080", ws: true },
    },
  },
});
