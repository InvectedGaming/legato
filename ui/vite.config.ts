import { fileURLToPath } from "node:url";
import { defineConfig } from "vitest/config";
import type { Plugin } from "vite";
import preact from "@preact/preset-vite";

const here = (p: string) => fileURLToPath(new URL(p, import.meta.url));

// Dev only: `npm run dev` proxies /api to a running mixer (AUDIOMIXER_DEV_URL, default http://127.0.0.1:47801) and writes
// AUDIOMIXER_TOKEN into the page, standing in for the server's own token injection. The production page keeps the
// placeholder; the server replaces it per request (src/AudioMixer.App/Api/ApiToken.cs).
const target = process.env.AUDIOMIXER_DEV_URL ?? "http://127.0.0.1:47801";
const devToken = (): Plugin => ({
  name: "audiomixer-dev-token",
  apply: "serve",
  transformIndexHtml: (html) => html.replace("__AUDIOMIXER_TOKEN__", process.env.AUDIOMIXER_TOKEN ?? ""),
});

export default defineConfig({
  plugins: [preact(), devToken()],
  resolve: {
    alias: {
      "@client": here("../clients/ts/src/index.ts"),
      // clients/ts imports openapi-fetch; resolve it from this package so clients/ts needs no install of its own.
      "openapi-fetch": here("./node_modules/openapi-fetch"),
    },
  },
  build: {
    outDir: here("../src/AudioMixer.App/wwwroot"),
    emptyOutDir: true,
    target: "es2022",
    assetsInlineLimit: 0,
    reportCompressedSize: false,
  },
  server: {
    port: 5173,
    strictPort: true,
    proxy: {
      // The mixer rejects foreign Host/Origin headers, so present the proxy as the mixer's own origin.
      "/api": {
        target,
        changeOrigin: true,
        ws: true,
        configure: (proxy) => {
          proxy.on("proxyReq", (req) => req.setHeader("origin", target));
          proxy.on("proxyReqWs", (req) => req.setHeader("origin", target));
        },
      },
    },
  },
  test: {
    include: ["test/**/*.test.ts"],
    environment: "node",
  },
});
