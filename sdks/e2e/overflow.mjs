// The queue overflows while the server is away. After it returns: what was queued arrives, the loss is
// reported once with the right number, and a refused key does not cause endless requests.
import { createServer } from 'node:http'
import { gunzipSync } from 'node:zlib'
import { createLogger } from '../node/index.js'
let mode = 503, requests = 0; const lines = []
const srv = createServer((q, s) => { const b = []; q.on('data', (d) => b.push(d)); q.on('end', () => { requests++; if (mode === 201) lines.push(...gunzipSync(Buffer.concat(b)).toString().trim().split('\n').map((l) => JSON.parse(l))); s.writeHead(mode).end() }) })
await new Promise((r) => srv.listen(0, r))
const log = createLogger({ url: `http://127.0.0.1:${srv.address().port}`, key: 'k', service: 's', periodMs: 100 })
for (let i = 0; i < 15_000; i++) log.info('Order {OrderId} created', { OrderId: i })
await new Promise((r) => setTimeout(r, 700)); mode = 201
await new Promise((r) => setTimeout(r, 4000))
const kept = lines.filter((l) => l['@mt'].startsWith('Order')), loss = lines.filter((l) => l.Dropped)
const reported = loss.reduce((n, l) => n + l.Dropped, 0)
console.log(`kept ${kept.length}, reported lost ${reported} in ${loss.length} line(s)`)
mode = 401; requests = 0; log.info('x'); await new Promise((r) => setTimeout(r, 2000))
console.log(`requests after a refusal: ${requests}`)
const ok = kept.length + reported === 15_000 && loss.length === 1 && requests === 1
console.log(ok ? 'ok' : 'FAIL'); await log.close(); srv.close(); process.exit(ok ? 0 : 1)
