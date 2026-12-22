import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// `npm run dev` serves the page on 5173 and passes /api to the .NET server on 5180.
// `npm run build` writes the finished page into the API's wwwroot, which then serves it itself.
export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    proxy: { "/api": { target: "http://127.0.0.1:5180", changeOrigin: false } },
  },
  build: {
    outDir: "../src/Vigil.Api/wwwroot",
    emptyOutDir: true,
  },
});
