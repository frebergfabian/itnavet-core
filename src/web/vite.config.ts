import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// Utvecklingsservern skickar API-anrop vidare till backend så att allt är same-origin
// i webbläsaren, precis som bakom Nginx i drift.
export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    strictPort: true,
    // Backend kör HTTPS även lokalt (dev-certifikat) eftersom cookies och CSRF kräver det.
    proxy: {
      "/api": { target: "https://localhost:5443", secure: false },
      "/health": { target: "https://localhost:5443", secure: false },
    },
  },
  build: {
    outDir: "dist",
    assetsDir: "assets",
    sourcemap: false,
    // Inga inlinade skript eller data-URL:er för JS; CSP tillåter bara 'self'.
    assetsInlineLimit: 0,
  },
});
