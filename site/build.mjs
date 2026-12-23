// Builds the static site into dist/. No framework: templates are plain functions, esbuild bundles CSS and JS.
//   node build.mjs                 production build
//   node build.mjs --serve 4330    development server: renders on request, reloads the page on a change
//   node build.mjs --preview 4331  production build, then serves dist/ with compression
import { build } from 'esbuild'
import { createServer } from 'node:http'
import { createReadStream, existsSync, watch } from 'node:fs'
import { cp, mkdir, readFile, rm, writeFile } from 'node:fs/promises'
import { createHash } from 'node:crypto'
import { extname, join, normalize } from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { gzipSync } from 'node:zlib'

const root = fileURLToPath(new URL('.', import.meta.url)), src = join(root, 'src'), dist = join(root, 'dist'), pub = join(root, 'public')
const args = process.argv.slice(2), dev = args[0] === '--serve', port = Number(args[1] ?? 0)
const types = { '.html': 'text/html; charset=utf-8', '.css': 'text/css; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.svg': 'image/svg+xml', '.png': 'image/png', '.woff2': 'font/woff2', '.txt': 'text/plain; charset=utf-8', '.xml': 'application/xml; charset=utf-8' }
const hash = (b) => createHash('sha256').update(b).digest('hex').slice(0, 10)

/** Returns every file of the site as a map from path to content. */
async function render() {
  const files = new Map()
  const out = await build({
    entryPoints: { app: join(src, 'app.js'), style: join(src, 'style.css') }, bundle: true, write: false, outdir: '/a', minify: !dev, target: ['es2021', 'chrome100', 'safari15.4', 'firefox100'], format: 'esm',
    loader: { '.woff2': 'file' }, assetNames: '[name]-[hash]', publicPath: '/a', logLevel: 'silent', legalComments: 'none',
  })
  let css = '', js = ''; const fonts = []
  for (const f of out.outputFiles) {
    const name = f.path.replaceAll('\\', '/').split('/').pop()
    if (name.endsWith('.css')) css = f.text
    else if (name.endsWith('.js')) { js = `/a/app-${hash(f.contents)}.js`; files.set(js, Buffer.from(f.contents)) }
    else { files.set('/a/' + name, Buffer.from(f.contents)); fonts.push('/a/' + name) }
  }
  // Templates are bundled too, so an edit is seen without restarting the server.
  const page = await build({ entryPoints: [join(src, 'page.js')], bundle: true, write: false, platform: 'node', format: 'esm', logLevel: 'silent' })
  const { pages, lost, sitemap, robots } = await import('data:text/javascript;base64,' + Buffer.from(page.outputFiles[0].contents).toString('base64') + '#' + Date.now())
  for (const [path, html] of Object.entries(pages({ css, js, fonts, dev }))) files.set(path + 'index.html', Buffer.from(html))
  files.set('/404.html', Buffer.from(lost({ css })))
  for (const f of ['OFL-mona-sans.txt', 'OFL-cascadia-mono.txt']) files.set('/a/' + f, await readFile(join(src, 'fonts', f)))
  files.set('/sitemap.xml', Buffer.from(sitemap())); files.set('/robots.txt', Buffer.from(robots()))
  return files
}

async function write() {
  const t = performance.now(), files = await render()
  await rm(dist, { recursive: true, force: true }); await mkdir(dist, { recursive: true })
  if (existsSync(pub)) await cp(pub, dist, { recursive: true })
  for (const [p, b] of files) { const f = join(dist, p); await mkdir(join(f, '..'), { recursive: true }); await writeFile(f, b) }
  for (const [p, b] of files) if (/\.(html|js|css)$/.test(p)) console.log(p.padEnd(26), String(b.length).padStart(8), 'B', String(gzipSync(b).length).padStart(7), 'B gzip')
  console.log(`built in ${Math.round(performance.now() - t)} ms`)
}

function serve(get) {
  const clients = new Set()
  createServer(async (q, r) => {
    const path = normalize(decodeURIComponent(new URL(q.url, 'http://x').pathname)).replaceAll('\\', '/')
    if (path === '/__reload') { r.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-store' }); r.write('\n'); clients.add(r); q.on('close', () => clients.delete(r)); return }
    if (path.includes('..')) return r.writeHead(400).end()
    if (!extname(path) && !path.endsWith('/')) return r.writeHead(308, { location: path + '/' }).end()
    const file = path.endsWith('/') ? path + 'index.html' : path, type = types[extname(file)] ?? 'application/octet-stream'
    const body = await get(file)
    if (body) {
      const zip = /text|svg|xml|javascript/.test(type) && /gzip/.test(q.headers['accept-encoding'] ?? '')
      r.writeHead(200, { 'content-type': type, 'cache-control': !dev && file.startsWith('/a/') ? 'public, max-age=31536000, immutable' : 'no-cache', ...(zip && { 'content-encoding': 'gzip' }) }); return r.end(zip ? gzipSync(body) : body)
    }
    if (existsSync(join(pub, file))) { r.writeHead(200, { 'content-type': type }); return createReadStream(join(pub, file)).pipe(r) }
    r.writeHead(404, { 'content-type': types['.html'] }).end(await get('/404.html'))
  }).listen(port, '127.0.0.1', () => console.log(`http://localhost:${port}`)).on('error', (e) => { console.error(e.message); process.exit(1) })
  return () => { for (const c of clients) c.write('data: reload\n\n') }
}

if (dev) {
  // A broken edit keeps the last good version online.
  let last = await render(), timer
  const reload = serve(async (f) => last.get(f))
  watch(src, { recursive: true }, () => { clearTimeout(timer); timer = setTimeout(async () => { try { last = await render(); reload() } catch (e) { console.error(e.message) } }, 120) })
} else {
  await write()
  if (args[0] === '--preview') serve((f) => readFile(join(dist, f)).catch(() => null))
}
