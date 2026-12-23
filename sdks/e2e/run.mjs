// Runs the same small program in every language against a real server and checks the result
// where people look (search API) and where AI agents look (MCP).
//   node sdks/e2e/run.mjs http://localhost:8080 INGEST_KEY READ_KEY [names...]
// Every SDK goes through a proxy that first refuses connections, then answers 503, then works:
// all lines must arrive, exactly once.
import { spawn } from 'node:child_process'
import { createServer, request } from 'node:http'
import { fileURLToPath } from 'node:url'
import { delimiter } from 'node:path'
import { existsSync } from 'node:fs'

const [url = 'http://localhost:18080', ingest = 'dev-ingest-key', read, ...only] = process.argv.slice(2)
// SDKS_DIR: programs that use the published packages, see tools/try-registry.sh
const root = process.env.SDKS_DIR ?? fileURLToPath(new URL('..', import.meta.url)), N = 1200, exe = process.platform === 'win32' ? '.exe' : ''
if (!read) { console.error('a read key is needed'); process.exit(2) }
const docker = (image, dir, ...cmd) => ['docker', ['run', '--rm', '--name', `ringpine-e2e-${dir}-${process.pid}`, '--add-host', 'host.docker.internal:host-gateway', '-v', `${root}${dir}:/app`, '-w', '/app', image, ...cmd]]
const jars = (d) => `${root}java/target/classes${delimiter}${root}java/target/dependency/*`
// name: [command, exception type the server must recognise, needs a source file, goes through docker]
const CASES = {
  serilog: [(u, a) => ['dotnet', [`${root}dotnet/e2e/bin/Debug/net10.0/e2e.dll`, 'serilog', u, ...a]], 'InvalidOperationException', true],
  mel: [(u, a) => ['dotnet', [`${root}dotnet/e2e/bin/Debug/net10.0/e2e.dll`, 'mel', u, ...a]], 'InvalidOperationException', true],
  nlog: [(u, a) => ['dotnet', [`${root}dotnet/e2e/bin/Debug/net10.0/e2e.dll`, 'nlog', u, ...a]], 'InvalidOperationException', true],
  node: [(u, a) => ['node', [`${root}node/e2e.mjs`, 'node', u, ...a]], 'TypeError', true],
  pino: [(u, a) => ['node', [`${root}node/e2e.mjs`, 'pino', u, ...a]], 'TypeError', true],
  winston: [(u, a) => ['node', [`${root}node/e2e.mjs`, 'winston', u, ...a]], 'TypeError', true],
  python: [(u, a) => ['python', [`${root}python/e2e.py`, u, ...a]], 'ValueError', true],
  go: [(u, a) => [process.env.SDKS_DIR ? `${root}.dev/bin/e2e-go${exe}` : `${root}../.dev/bin/e2e-go${exe}`, [u, ...a]], '*errors.errorString', true],
  java: [(u, a) => ['java', ['-cp', jars(), 'com.milvasoft.ringpine.e2e.Main', 'logback', u, ...a]], 'IllegalStateException', true],
  log4j2: [(u, a) => ['java', ['-cp', jars(), 'com.milvasoft.ringpine.e2e.Main', 'log4j2', u, ...a]], 'IllegalStateException', true],
  php: [(u, a) => docker('php:8.3-cli', 'php', 'php', 'e2e.php', u, ...a), 'DomainException', true, true],
  ruby: [(u, a) => docker('ruby:3.3-slim', 'ruby', 'ruby', 'e2e.rb', u, ...a), 'ArgumentError', true, true],
  rust: [(u, a) => [`${root}rust/target/debug/examples/e2e${exe}`, [u, ...a]], 'PaymentError', true],
}

const api = async (path) => { const r = await fetch(url + '/api' + path, { headers: { 'x-api-key': read } }); if (!r.ok) throw new Error(`${path}: ${r.status} ${await r.text()}`); return r.json() }
async function mcp(name, args) {
  const r = await fetch(url + '/mcp', { method: 'POST', headers: { authorization: 'Bearer ' + read, 'content-type': 'application/json', accept: 'application/json, text/event-stream' }, body: JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name, arguments: args } }) })
  const t = await r.text(), line = t.split('\n').find((l) => l.startsWith('data:'))
  return JSON.parse(line ? line.slice(5) : t).result.content[0].text
}

/** Closed for `closedMs`, then `busy` answers of 503, then a plain proxy. */
async function flakyProxy(closedMs, busy) {
  let refused = 0, requests = 0
  const srv = createServer((q, s) => {
    requests++
    if (refused < busy) { refused++; q.resume(); q.on('end', () => s.writeHead(503, { 'retry-after': '1' }).end()); return }
    const up = request(url + q.url, { method: q.method, headers: { ...q.headers, host: new URL(url).host } }, (r) => { s.writeHead(r.statusCode, r.headers); r.pipe(s) })
    up.on('error', () => s.destroy()); q.pipe(up)
  })
  await new Promise((r) => srv.listen(0, '127.0.0.1', r))
  const { port } = srv.address()
  await new Promise((r) => srv.close(r))
  setTimeout(() => srv.listen(port, '127.0.0.1'), closedMs)
  return { port, stop: () => { srv.closeAllConnections(); srv.close() }, get stats() { return `${refused}x503, ${requests} requests` } }
}

async function run(name) {
  const [make, type, source, inDocker] = CASES[name], id = `${name}-${Date.now().toString(36)}`, service = `e2e-${name}`, started = Date.now()
  const proxy = await flakyProxy(inDocker ? 3000 : 1500, 1)
  const [cmd, args] = make(`http://${inDocker ? 'host.docker.internal' : '127.0.0.1'}:${proxy.port}`, [ingest, service, id, String(N)])
  const out = await new Promise((done) => {
    let text = ''
    const p = spawn(cmd, args, { env: { ...process.env, PYTHONPATH: `${root}python` } })
    const t = setTimeout(() => { text += '\nTIMEOUT'; p.kill() }, 60_000)
    p.stdout.on('data', (d) => (text += d)); p.stderr.on('data', (d) => (text += d))
    p.on('error', (e) => { clearTimeout(t); done({ code: -1, text: e.message }) }); p.on('close', (code) => { clearTimeout(t); done({ code, text }) })
  })
  const took = Date.now() - started
  proxy.stop()
  const q = encodeURIComponent(`Run = "${id}"`), bad = []
  let total = 0
  for (let i = 0; i < 40; i++) {
    total = (await api(`/histogram?from=1h&buckets=10&query=${q}`)).rows.reduce((n, r) => n + Number(r.n), 0)
    if (total >= N + 2) break
    await new Promise((r) => setTimeout(r, 500))
  }
  if (out.code !== 0) bad.push(`exit code ${out.code}`)
  if (total !== N + 2) bad.push(`${total} lines arrived, expected ${N + 2}`)
  const errors = (await api(`/search?from=1h&query=${q}${encodeURIComponent(' and level = error')}`)).rows, e = errors[0]
  if (errors.length !== 1) bad.push(`${errors.length} error lines`)
  else {
    if (!e.exception_type.endsWith(type)) bad.push(`exception type "${e.exception_type}"`)
    if (source && !(e.source_file && e.source_line)) bad.push(`no source line (${e.source_file}:${e.source_line})`)
    if (!e.message.includes('Payment failed for 7')) bad.push(`message "${e.message}"`)
    if (e.service !== service || e.env !== 'e2e') bad.push(`service/env ${e.service}/${e.env}`)
    if (!e.version) bad.push('no version')
  }
  const patterns = (await api(`/patterns?from=1h&level=trace&service=${service}`)).filter((p) => p.template.startsWith('Order'))
  if (patterns.length !== 1) bad.push(`"Order … created" became ${patterns.length} patterns`)
  if (!(await mcp('list_patterns', { from: '1h', service })).includes('Payment failed')) bad.push('MCP does not show the error')
  if (!(await mcp('search_logs', { from: '1h', query: `Run = "${id}" and level = error` })).includes('Payment failed for 7')) bad.push('MCP search does not find the error')
  console.log(`${bad.length ? 'FAIL' : 'ok  '} ${name.padEnd(8)} ${total}/${N + 2} lines, ${(took / 1000).toFixed(1)}s, ${proxy.stats}, ${e?.exception_type} at ${e?.source_file.split(/[\\/]/).pop()}:${e?.source_line}${bad.length ? '\n     ' + bad.join('\n     ') + '\n     output: ' + out.text.trim().slice(-600) : ''}`)
  return !bad.length
}

let ok = true
for (const n of only.length ? only : Object.keys(CASES)) ok = (await run(n)) && ok
process.exit(ok ? 0 : 1)
