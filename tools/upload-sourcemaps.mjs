#!/usr/bin/env node
// Derlemeden çıkan source map'leri sunucuya yükler. Bağımlılığı yoktur; Node 20 ve üstünde tek dosya olarak çalışır.
import { readFileSync, readdirSync, statSync, unlinkSync } from 'node:fs'
import { join, relative } from 'node:path'
import { parseArgs } from 'node:util'
import { gzipSync } from 'node:zlib'

const HELP = `Usage: node upload-sourcemaps.mjs <folder> --service <name> --version <version> [options]

Uploads every .map file under the folder, so that errors of minified JavaScript show the original file and line.
Service and version must be the same as in the log lines.

  --prefix <path>    Put before the file names, for example assets/ when the folder is the assets folder itself
  --delete           Delete the .map files from the folder after the upload, so they are not published
  --project <id>     Only for a key that may use more than one project
  --url, --key       Instead of the environment variables below
  --help

Environment:
  RINGPINE_URL       address of the server, for example https://logs.example.com
  RINGPINE_KEY       API key; a sending key is enough

Exit codes: 0 done, 1 failed, 2 wrong usage`
const stop = (text, code = 2) => { console.error(text); process.exit(code) }

let o, folder
try {
  const a = parseArgs({ allowPositionals: true, options: { service: { type: 'string' }, version: { type: 'string' }, prefix: { type: 'string', default: '' }, delete: { type: 'boolean' }, project: { type: 'string' }, url: { type: 'string' }, key: { type: 'string' }, help: { type: 'boolean' } } })
  o = a.values; folder = a.positionals[0]
} catch (e) { stop(e.message) }
if (o.help) { console.log(HELP); process.exit(0) }
const url = (o.url ?? process.env.RINGPINE_URL ?? '').replace(/\/+$/, ''), key = o.key ?? process.env.RINGPINE_KEY
if (!folder || !o.service || !o.version || !url || !key) stop(HELP)

let files
try { files = readdirSync(folder, { recursive: true }).map(String).filter((f) => f.endsWith('.map') && !f.endsWith('.css.map') && !/(^|[\\/])node_modules[\\/]/.test(f) && statSync(join(folder, f)).isFile()).sort() } catch (e) { stop(e.message, 1) }
if (!files.length) stop(`No .map files in ${folder}. Turn source maps on in the build.`, 1)

const wait = (ms) => new Promise((r) => setTimeout(r, ms))
async function upload(f) {
  const path = join(folder, f), name = o.prefix + relative(folder, path).replaceAll('\\', '/'), body = gzipSync(readFileSync(path))
  const q = new URLSearchParams({ service: o.service, version: o.version, file: name })
  for (let i = 0; ; i++) {
    let error
    try {
      const r = await fetch(`${url}/api/sourcemaps?${q}`, { method: 'POST', headers: { authorization: `Bearer ${key}`, 'content-type': 'application/json', 'content-encoding': 'gzip', ...(o.project && { 'x-project': o.project }) }, body, signal: AbortSignal.timeout(120e3) })
      if (r.ok) return console.log(`${name}  ${(body.length / 1024).toFixed(0)} KB`)
      const text = await r.text()
      try { error = JSON.parse(text).error } catch { error = text.slice(0, 200) }
      // Yanlış istek yeniden denenince de yanlıştır; dolu ya da kapalı sunucu ise düzelebilir
      if (r.status < 500 && r.status !== 429 && error !== 'sourcemap_busy') throw Object.assign(new Error(`${name}: ${r.status} ${error}`), { final: true })
      error = `${r.status} ${error}`
    } catch (e) { if (e.final) throw e; error ??= e.cause?.message ?? e.message }
    if (i >= 4) throw new Error(`${name}: ${error}`)
    await wait(1000 * 2 ** i)
  }
}

try {
  for (const f of files) await upload(f)
  if (o.delete) for (const f of files) unlinkSync(join(folder, f))
  console.log(`${files.length} source maps of ${o.service} ${o.version} uploaded`)
} catch (e) { stop(e.message, 1) }
