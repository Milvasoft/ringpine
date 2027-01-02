import react from '@vitejs/plugin-react'
import { readFileSync } from 'node:fs'
import { defineConfig } from 'vite'

const brand = JSON.parse(readFileSync(new URL('../brand.json', import.meta.url), 'utf8')) as { name: string }
// Ana ekrana eklenen uygulamanın sistem çubukları bu renkle boyanır; temayla değişmez, koyu zemin seçildi (app.css, --bg)
const manifest = JSON.stringify({
  id: '/', name: brand.name, short_name: brand.name, start_url: '/', scope: '/', display: 'standalone', orientation: 'any', theme_color: '#0c0c0c', background_color: '#0c0c0c',
  icons: [...[192, 512].map((n) => ({ src: `/icon-${n}.png`, sizes: `${n}x${n}`, type: 'image/png' })), { src: '/icon-maskable-512.png', sizes: '512x512', type: 'image/png', purpose: 'maskable' }],
})
const api = process.env.API ?? 'http://localhost:18080'

export default defineConfig({
  plugins: [react(), { name: 'brand', transformIndexHtml: (h) => h.replaceAll('%BRAND%', brand.name) }, {
    name: 'manifest',
    configureServer: (s) => { s.middlewares.use('/manifest.webmanifest', (_, r) => { r.setHeader('content-type', 'application/manifest+json'); r.end(manifest) }) },
    generateBundle() { this.emitFile({ type: 'asset', fileName: 'manifest.webmanifest', source: manifest }) },
  }],
  define: { __BRAND__: JSON.stringify(brand) },
  build: { outDir: '../src/Server/wwwroot', emptyOutDir: true, chunkSizeWarningLimit: 700 },
  server: { port: 5199, strictPort: true, proxy: { '/api': api, '/ingest': api } },
})
