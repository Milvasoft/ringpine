import react from '@vitejs/plugin-react'
import { readFileSync } from 'node:fs'
import { defineConfig } from 'vite'

const brand = JSON.parse(readFileSync(new URL('../brand.json', import.meta.url), 'utf8')) as { name: string }
// Ana ekrana eklenen uygulamanın sistem çubukları bu renkle boyanır. Renk dosyada sabittir: her tema için ayrı dosya vardır, main.tsx seçer (renkler app.css, --bg).
// Kimlik iki dosyada aynıdır, yoksa tarayıcı ikinci bir uygulama sayar
const manifest = (color: string) => JSON.stringify({
  id: '/', name: brand.name, short_name: brand.name, start_url: '/', scope: '/', display: 'standalone', orientation: 'any', theme_color: color, background_color: color,
  icons: [...[192, 512].map((n) => ({ src: `/icon-${n}.png`, sizes: `${n}x${n}`, type: 'image/png' })), { src: '/icon-maskable-512.png', sizes: '512x512', type: 'image/png', purpose: 'maskable' }],
})
const manifests = { 'manifest.webmanifest': manifest('#0c0c0c'), 'manifest-light.webmanifest': manifest('#f5f5f5') }
const api = process.env.API ?? 'http://localhost:18080'

export default defineConfig({
  plugins: [react(), { name: 'brand', transformIndexHtml: (h) => h.replaceAll('%BRAND%', brand.name) }, {
    name: 'manifest',
    configureServer: (s) => { for (const [name, text] of Object.entries(manifests)) s.middlewares.use('/' + name, (_, r) => { r.setHeader('content-type', 'application/manifest+json'); r.end(text) }) },
    generateBundle() { for (const [fileName, source] of Object.entries(manifests)) this.emitFile({ type: 'asset', fileName, source }) },
  }],
  define: { __BRAND__: JSON.stringify(brand) },
  build: { outDir: '../src/Server/wwwroot', emptyOutDir: true, chunkSizeWarningLimit: 700 },
  server: { port: 5199, strictPort: true, proxy: { '/api': api, '/ingest': api } },
})
