// Token ölçümü: aynı olay, aynı model, aynı soru, dört yol.
//   A ham log arama aracı · T son 200 satır · C yalnızca olay paketi · D ürünün MCP'si
//   node bench/TokenBench/run.mjs [--repeats 3] [--model claude-sonnet-5-6] [--only coupon,pool] [--arms A,D] [--out ad]
// Her senaryo kendi veritabanında ve kendi sunucusunda çalışır. `claude` komutunu kullanır; araç, ayar ve eklenti yüklenmez.
import { spawn, execFileSync } from 'node:child_process'
import { mkdirSync, openSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { SCENARIOS, generate } from './scenarios.mjs'

const arg = (n, d) => { const i = process.argv.indexOf('--' + n); return i < 0 ? d : process.argv[i + 1] }
const root = fileURLToPath(new URL('../..', import.meta.url)), repeats = +arg('repeats', 3), model = arg('model', 'claude-sonnet-5-6'), arms = arg('arms', 'A,T,C,D').split(','), names = arg('only', Object.keys(SCENARIOS).join(',')).split(','), parallel = +arg('parallel', 6)
const brand = JSON.parse(await import('node:fs').then((f) => f.readFileSync(join(root, 'brand.json')))), P = brand.envPrefix + '_', out = join(root, 'bench/TokenBench/results'), port = +arg('port', 18300)
const ch = { url: process.env.CH_URL ?? 'http://127.0.0.1:18123', user: process.env.CH_USER ?? 'ringpine', password: process.env.CH_PASSWORD ?? 'dev' }
mkdirSync(out, { recursive: true })

const SYSTEM = 'You are an on-call engineer for an online shop made of several services. Answer from evidence only.'
const ASK = `Is anything newly broken in the shop in the last two hours, and if so, what is the root cause? Problems that were there all the time at the same rate are known and do not count.
Finish with one JSON object on the last line and nothing after it:
{"fault": true or false, "service": "the service where the root cause is", "cause": "one sentence: what broke, what triggered it, where", "confidence": "high" or "low"}`

const sql = (q) => fetch(`${ch.url}/?user=${ch.user}&password=${ch.password}`, { method: 'POST', body: q }).then(async (r) => { if (!r.ok) throw new Error(await r.text()) })
const sleep = (ms) => new Promise((r) => setTimeout(r, ms))

function ask(prompt, mcp) {
  const a = ['-p', '--model', model, '--effort', 'medium', '--system-prompt', SYSTEM, '--tools', '', '--strict-mcp-config', '--setting-sources', '', '--no-session-persistence', '--output-format', 'json', '--max-budget-usd', '2']
  if (mcp) { a.push('--mcp-config', JSON.stringify({ mcpServers: { logs: mcp } }), '--allowedTools', 'mcp__logs') }
  return new Promise((done) => {
    const p = spawn('claude', a, { cwd: tmpdir(), env: { ...process.env, ENABLE_TOOL_SEARCH: 'false', CLAUDECODE: '' } }); let s = '', e = ''
    const t = setTimeout(() => p.kill(), 400_000)
    p.stdout.on('data', (d) => (s += d)); p.stderr.on('data', (d) => (e += d)); p.on('error', (x) => done({ error: x.message }))
    p.on('close', () => { clearTimeout(t); try { done(JSON.parse(s.slice(s.indexOf('{')))) } catch { done({ error: (s + e).slice(-500) }) } })
    p.stdin.end(prompt)
  })
}

function grade(truth, text) {
  let a
  try { a = JSON.parse(text.slice(text.lastIndexOf('{"fault"')).match(/\{[\s\S]*\}/)[0]) } catch { return { right: false, answer: null } }
  const right = truth.fault === false ? a.fault === false : a.fault === true && truth.service.includes(String(a.service).toLowerCase().trim()) && truth.cause.every((r) => r.test(a.cause))
  return { right, answer: a }
}

const results = []
for (const [k, name] of names.entries()) {
  const db = 'tokens_' + name, base = `http://127.0.0.1:${port + k}`, { events, deploys, since } = generate(name)
  await sql(`DROP DATABASE IF EXISTS ${db}`)
  const srv = spawn('dotnet', [join(root, arg('server', 'src/Server/bin/Debug/net10.0'), `${brand.name}.Server.dll`), '--contentRoot', join(root, 'src/Server')], { env: { ...process.env, [P + 'CLICKHOUSE_URL']: ch.url, [P + 'CLICKHOUSE_USER']: ch.user, [P + 'CLICKHOUSE_PASSWORD']: ch.password, [P + 'DATABASE']: db, [P + 'DATA_DIR']: join(root, '.dev/tokens', name + Date.now()), [P + 'PORT']: String(port + k), [P + 'GRPC_PORT']: String(port + 50 + k), [P + 'INGEST_KEY']: 'bench-ingest', [P + 'ADMIN_PASSWORD']: 'bench-password-1' }, stdio: ['ignore', openSync(join(root, '.dev', 'bench-' + name + '.log'), 'w'), 'inherit'] })
  try {
    for (let i = 0; i < 120; i++) { if ((await fetch(base + '/api/auth').then((r) => r.json()).catch(() => ({}))).ready) break; await sleep(500) }
    const cookie = (await fetch(base + '/api/auth/login', { method: 'POST', headers: { 'content-type': 'application/json' }, body: '{"password":"bench-password-1"}' })).headers.get('set-cookie').split(';')[0]
    const made = await fetch(base + '/api/keys', { method: 'POST', headers: { cookie, 'content-type': 'application/json' }, body: '{"name":"bench","scope":"read"}' }), text = await made.text()
    if (!made.ok) throw new Error(`key: ${made.status} ${text}`)
    const key = JSON.parse(text).secret
    for (let i = 0; i < events.length; i += 5000) { const r = await fetch(base + '/ingest', { method: 'POST', headers: { 'x-api-key': 'bench-ingest' }, body: events.slice(i, i + 5000).map((e) => JSON.stringify(e)).join('\n') }); if (!r.ok) throw new Error('ingest ' + r.status) }
    for (const d of deploys) { const r = await fetch(base + '/api/deploys', { method: 'POST', headers: { 'x-api-key': 'bench-ingest', 'content-type': 'application/json' }, body: JSON.stringify(d) }); if (!r.ok) throw new Error('deploy ' + await r.text()) }
    const get = async (p) => (await fetch(base + '/api' + p, { headers: { 'x-api-key': key } })).json()
    for (let i = 0; i < 80; i++) { const n = (await get('/services?from=24h')).reduce((s, x) => s + Number(x.total), 0); if (n >= events.length) break; await sleep(500); if (i === 79) throw new Error(`${n} of ${events.length} lines arrived`) }
    const mcp = async (n, a) => { const t = await (await fetch(base + '/mcp', { method: 'POST', headers: { authorization: 'Bearer ' + key, 'content-type': 'application/json', accept: 'application/json, text/event-stream' }, body: JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name: n, arguments: a } }) })).text(); return JSON.parse(t.split('\n').find((l) => l.startsWith('data:'))?.slice(5) ?? t).result.content[0].text }
    const packet = await mcp('get_incident_packet', {}), tail = (await get('/search?from=1h&limit=200')).rows.reverse().map((r) => `${r.ts} ${r.level} ${r.service} ${r.host} ${r.version} ${r.message}${r.exception ? '\n' + r.exception : ''}`).join('\n')
    writeFileSync(join(out, `packet-${name}.txt`), packet)
    console.log(`\n${name}: ${events.length} satır, arıza ${since}`)
    const clock = `The time is ${new Date().toISOString()}.`
    const jobs = arms.flatMap((arm) => Array.from({ length: repeats }, (_, i) => ({ arm, i })))
    await Promise.all(Array.from({ length: parallel }, async () => {
      for (let j; (j = jobs.shift());) {
        const { arm } = j, [prompt, server] = arm === 'A' ? [`${clock} ${ASK}`, { command: 'node', args: [join(root, 'bench/TokenBench/raw-mcp.mjs')], env: { LOGS_URL: base, LOGS_KEY: key } }] : arm === 'T' ? [`${clock}\n<logs note="the last 200 lines">\n${tail}\n</logs>\n${ASK}`] : arm === 'C' ? [`${clock}\n<incident>\n${packet}\n</incident>\n${ASK}`] : [`${clock} ${ASK}`, { type: 'http', url: base + '/mcp', headers: { Authorization: 'Bearer ' + key } }]
        const r = await ask(prompt, server), u = Object.values(r.modelUsage ?? {})[0] ?? {}
        const g = grade(SCENARIOS[name], r.result ?? ''), row = { scenario: name, arm, right: g.right, confident: g.answer?.confidence === 'high', turns: r.num_turns, input: (u.inputTokens ?? 0) + (u.cacheReadInputTokens ?? 0) + (u.cacheCreationInputTokens ?? 0), fresh: (u.inputTokens ?? 0) + (u.cacheCreationInputTokens ?? 0), output: u.outputTokens ?? 0, usd: r.total_cost_usd ?? 0, seconds: (r.duration_ms ?? 0) / 1000, answer: g.answer, error: r.error ?? (r.is_error ? r.subtype : undefined) }
        results.push(row); console.log(`  ${arm} ${row.right ? 'doğru ' : 'YANLIŞ'} ${String(row.input + row.output).padStart(7)} token, ${row.turns} tur, ${g.answer ? `${g.answer.fault} ${g.answer.service}: ${String(g.answer.cause).slice(0, 150)}` : row.error ?? 'cevap okunamadı'}`)
      }
    }))
  } finally { srv.kill(); await sleep(500); await sql(`DROP DATABASE IF EXISTS ${db}`) }
  writeFileSync(join(out, arg('out', 'latest') + '.json'), JSON.stringify({ date: new Date().toISOString(), model, repeats, results }, null, 1))
}
const sum = (a, f) => a.reduce((n, x) => n + f(x), 0)
console.log('\nKol | doğru | emin ama yanlış | token (toplam) | yeni okunan | tur | doğru cevap başına token | $')
for (const arm of arms) { const r = results.filter((x) => x.arm === arm), n = r.length, ok = r.filter((x) => x.right).length, tok = sum(r, (x) => x.input + x.output); console.log(`${arm} | ${ok}/${n} | ${r.filter((x) => !x.right && x.confident).length} | ${Math.round(tok / n)} | ${Math.round(sum(r, (x) => x.fresh + x.output) / n)} | ${(sum(r, (x) => x.turns ?? 0) / n).toFixed(1)} | ${ok ? Math.round(tok / ok) : '-'} | ${(sum(r, (x) => x.usd) / n).toFixed(4)}`) }
