// Serves a page on another origin that uses the browser SDK: node sdks/e2e/browser.mjs SERVER KEY RUN [PORT]
// Open it, then look for the run id. /down on this server answers 503 for the first two tries, then forwards.
import { createServer, request } from 'node:http'
import { readFileSync } from 'node:fs'
const [url, key, run, port = 18099] = process.argv.slice(2), sdk = readFileSync(new URL('../browser/index.js', import.meta.url))
let down = 2
createServer((q, s) => {
  if (q.url === '/sdk.js') return s.writeHead(200, { 'content-type': 'text/javascript' }).end(sdk)
  if (q.url === '/down/ingest') {
    if (down-- > 0) { q.resume(); return s.writeHead(503).end() }
    const up = request(url + '/ingest', { method: q.method, headers: { ...q.headers, host: new URL(url).host } }, (r) => { s.writeHead(r.statusCode); r.pipe(s) }); return q.pipe(up)
  }
  s.writeHead(200, { 'content-type': 'text/html' }).end(`<title>SDK test</title><p id=o>running</p><script type="module">
import { init } from '/sdk.js'
const o = { key: '${key}', env: 'e2e', version: '1.0.0', periodMs: 200 }
const a = init({ ...o, url: '${url}', service: 'e2e-browser' }), b = init({ ...o, url: location.origin + '/down', service: 'e2e-browser-retry', captureErrors: false })
for (let i = 0; i < 300; i++) { a.info('Order {OrderId} created', { OrderId: i, Run: '${run}' }); b.info('Order {OrderId} created', { OrderId: i, Run: '${run}' }) }
setTimeout(function failingPayment() { throw new RangeError('card was refused ${run}') })
Promise.reject(new TypeError('nobody waited ${run}'))
setTimeout(() => { o_.textContent = 'done' }, 6000); const o_ = document.getElementById('o')
</script>`)
}).listen(port)
