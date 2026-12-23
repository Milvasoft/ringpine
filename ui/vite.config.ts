import react from '@vitejs/plugin-react'
import { readFileSync } from 'node:fs'
import { defineConfig } from 'vite'

const brand = JSON.parse(readFileSync(new URL('../brand.json', import.meta.url), 'utf8')) as { name: string }
const api = process.env.API ?? 'http://localhost:18080'

export default defineConfig({
  plugins: [react(), { name: 'brand', transformIndexHtml: (h) => h.replaceAll('%BRAND%', brand.name) }],
  define: { __BRAND__: JSON.stringify(brand) },
  build: { outDir: '../src/Server/wwwroot', emptyOutDir: true, chunkSizeWarningLimit: 700 },
  server: { port: 5199, strictPort: true, proxy: { '/api': api, '/ingest': api } },
})
