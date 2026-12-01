import * as maplibregl from "maplibre-gl";
import type { StyleSpecification } from "maplibre-gl";
import { Protocol } from "pmtiles";
import { layers, namedFlavor } from "@protomaps/basemaps";
import type { AppConfig } from "./lib";

// MapLibre 6 ships its worker as separate ES modules. They are copied untouched to /maplibre/ at build time
// (re-bundling them breaks the worker handshake), and MapLibre is told where they are.
maplibregl.setWorkerUrl(new URL("/maplibre/maplibre-gl-worker.mjs", location.origin).href);

let pmtilesRegistered = false;

/**
 * Base map. Self-hosted PMTiles extract when the server has one (served at /tiles/montreal.pmtiles),
 * otherwise OpenFreeMap's free, keyless "positron" style (ADR 0002). Never the OSM tile servers.
 */
export function baseStyle(cfg: AppConfig): string | StyleSpecification {
  if (cfg.tiles !== "pmtiles") return "https://tiles.openfreemap.org/styles/positron";
  if (!pmtilesRegistered) {
    maplibregl.addProtocol("pmtiles", new Protocol().tile);
    pmtilesRegistered = true;
  }
  return {
    version: 8,
    glyphs: "https://protomaps.github.io/basemaps-assets/fonts/{fontstack}/{range}.pbf",
    sprite: "https://protomaps.github.io/basemaps-assets/sprites/v4/light",
    sources: {
      protomaps: {
        type: "vector",
        url: `pmtiles://${location.origin}/tiles/montreal.pmtiles`,
        attribution: '<a href="https://protomaps.com">Protomaps</a> © <a href="https://openstreetmap.org/copyright">OpenStreetMap</a>',
      },
    },
    layers: layers("protomaps", namedFlavor("light"), { lang: "fr" }),
  };
}

export const MONTREAL: [number, number] = [-73.62, 45.53];
export const BOUNDS: [[number, number], [number, number]] = [[-74.1, 45.35], [-73.4, 45.75]];

/** A white-outlined arrow as an SDF image, so its colour can follow the delay. */
export function addArrowImage(map: maplibregl.Map) {
  const size = 48;
  const c = document.createElement("canvas");
  c.width = c.height = size;
  const g = c.getContext("2d")!;
  g.fillStyle = "#000";
  g.beginPath();
  g.moveTo(size / 2, 4);
  g.lineTo(size - 9, size - 8);
  g.lineTo(size / 2, size - 16);
  g.lineTo(9, size - 8);
  g.closePath();
  g.fill();
  if (!map.hasImage("bus-arrow")) map.addImage("bus-arrow", g.getImageData(0, 0, size, size), { sdf: true, pixelRatio: 2 });
}
