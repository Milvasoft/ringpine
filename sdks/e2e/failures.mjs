// What must happen when things go wrong: a refused key, a server that never comes back, a full queue.
//   node sdks/e2e/failures.mjs http://localhost:8080
// The application must finish by itself, quickly, and say on stderr what happened and
// exactly how many lines were lost.
import { spawn } from 'node:child_process'
import { createServer } from 'node:http'
import { delimiter } from 'node:path'
import { fileURLToPath } from 'node:url'
const [url = 'http://localhost:18080', ...only] = process.argv.slice(2), root = fileURLToPath(new URL('..', import.meta.url)), exe = process.platform === 'win32' ? '.exe' : ''
const net = `${root}dotnet/e2e/bin/Debug/net10.0/e2e.dll`, cp = `${root}java/target/classes${delimiter}${root}java/target/dependency/*`
const docker = (image, dir, ...cmd) => ['docker', 'run', '--rm', '--add-host', 'host.docker.internal:host-gateway', '-v', `${root}${dir}:/app`, '-w', '/app', image, ...cmd]
const CASES = { serilog: ['dotnet', net, 'serilog'], mel: ['dotnet', net, 'mel'], nlog: ['dotnet', net, 'nlog'], node: ['node', `${root}node/e2e.mjs`, 'node'], pino: ['node', `${root}node/e2e.mjs`, 'pino'], winston: ['node', `${root}node/e2e.mjs`, 'winston'], python: ['python', `${root}python/e2e.py`], go: [`${root}../.dev/bin/e2e-go${exe}`], java: ['java', '-cp', cp, 'com.milvasoft.ringpine.e2e.Main', 'logback'], log4j2: ['java', '-cp', cp, 'com.milvasoft.ringpine.e2e.Main', 'log4j2'], ruby: docker('ruby:3.3-slim', 'ruby', 'ruby', 'e2e.rb'), rust: [`${root}rust/target/debug/examples/e2e${exe}`] }
const run = ([cmd, ...args], extra) => new Promise((done) => {
  const t0 = Date.now(), p = spawn(cmd, [...args, ...(cmd === 'docker' ? extra.map((x) => x.replace(/127\.0\.0\.1|localhost/, 'host.docker.internal')) : extra)], { env: { ...process.env, PYTHONPATH: `${root}python` } }); let err = ''
  const t = setTimeout(() => p.kill(), 40_000)
  p.stderr.on('data', (d) => (err += d)); p.stdout.resume(); p.on('error', (e) => done({ code: -1, err: e.message, ms: 0 }))
  p.on('close', (code) => { clearTimeout(t); done({ code, err, ms: Date.now() - t0 }) })
})
// Accepts connections and never answers.
const hang = createServer(() => {}); await new Promise((r) => hang.listen(0, '127.0.0.1', r))
let ok = true
// Three at a time: exit times are measured, so the programs must not slow each other down.
const left = Object.entries(CASES).filter(([n]) => !only.length || only.includes(n))
await Promise.all([1, 2, 3].map(async () => { for (let next; (next = left.shift());) await check(...next) }))
async function check(name, cmd) {
  const key = await run(cmd, [url, 'wrong-key', 'e2e-bad', 'x', '100'])
  const gone = await run(cmd, ['http://127.0.0.1:9', 'k', 'e2e-bad', 'x', '30000'])
  const slow = await run(cmd, [`http://127.0.0.1:${hang.address().port}`, 'k', 'e2e-bad', 'x', '2000'])
  const bad = []
  if (key.code !== 0 || !/401/.test(key.err)) bad.push(`refused key: exit ${key.code}, "${key.err.slice(0, 200)}"`)
  if (gone.code !== 0 || !/cannot reach/.test(gone.err)) bad.push(`no server: exit ${gone.code}, "${gone.err.slice(0, 200)}"`)
  if (gone.ms > 12_000) bad.push(`no server: took ${gone.ms} ms to exit`)
  if (gone.err.split('\n').filter((l) => /cannot reach/.test(l)).length > 1) bad.push('complained more than once')
  if (slow.code !== 0 || slow.ms > 12_000) bad.push(`server that never answers: exit ${slow.code} after ${slow.ms} ms`)
  // The scenario writes two lines more than it is asked for.
  for (const [what, r, n] of [['refused key', key, 102], ['no server', gone, 30_002], ['server that never answers', slow, 2002]]) {
    const said = [...r.err.matchAll(/(\d+) log lines were not delivered before the application closed/g)].map((m) => +m[1])
    if (said.length !== 1 || said[0] !== n) bad.push(`${what}: said ${said.join(', ') || 'nothing'} instead of ${n} lost lines, "${r.err.slice(-300)}"`)
  }
  ok &&= !bad.length
  console.log(`${bad.length ? 'FAIL' : 'ok  '} ${name.padEnd(8)} refused key ${key.ms} ms, no server ${gone.ms} ms, never answers ${slow.ms} ms${bad.map((b) => '\n     ' + b).join('')}`)
}
hang.closeAllConnections(); hang.close(); process.exit(ok ? 0 : 1)
