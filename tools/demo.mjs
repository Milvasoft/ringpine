// Örnek veri: dört servis, normal trafik, bir deploy ve ondan sonra başlayan bir hata.
// Kullanım: node tools/demo.mjs http://localhost:8080 INGEST_KEY [saat=24] [dakikadaki istek=30]
// --servers dört örnek sunucunun ölçülerini de gönderir ve durdurulana dek göndermeyi sürdürür (sunucu ancak veri geldikçe "açık" görünür)
const servers = process.argv.includes('--servers')
const [url = 'http://localhost:18080', key = 'dev-ingest-key', hours = '24', rpm = '30'] = process.argv.slice(2).filter((x) => x !== '--servers')
let seed = 42
const rnd = () => { let t = (seed = (seed + 0x6d2b79f5) | 0); t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296 }
const pick = (a) => a[Math.floor(rnd() * a.length)]
const hex = (n) => Array.from({ length: n }, () => Math.floor(rnd() * 16).toString(16)).join('')
const now = Date.now(), start = now - Number(hours) * 3600e3, deployAt = now - 2 * 3600e3
let batch = [], sent = 0, spans = {}, steps = 0
async function flush() {
  if (!batch.length) return
  const body = batch.map((x) => JSON.stringify(x)).join('\n')
  const r = await fetch(url + '/ingest', { method: 'POST', headers: { 'x-api-key': key }, body })
  if (!r.ok) throw new Error(`${r.status} ${await r.text()}`)
  sent += batch.length; batch = []
  const at = (o) => Object.entries(o).map(([key, v]) => ({ key, value: { stringValue: v } }))
  const t = await fetch(url + '/v1/traces', { method: 'POST', headers: { 'x-api-key': key, 'content-type': 'application/json' }, body: JSON.stringify({ resourceSpans: Object.entries(spans).map(([k, list]) => { const [service, version] = k.split(' '); return { resource: { attributes: at({ 'service.name': service, 'service.version': version, 'deployment.environment.name': 'prod' }) }, scopeSpans: [{ spans: list }] } }) }) })
  if (!t.ok) throw new Error(`${t.status} ${await t.text()}`)
  spans = {}
}
// Bir isteğin adımları: gateway → checkout → (inventory → redis, payment → banka), checkout → postgres. Her çağrı iki adımdır: çağıran (3) ve karşılayan (2)
const ns = (ms) => String(BigInt(Math.round(ms * 1000)) * 1000n)
const step = (tr, no, parent, t, ms, service, version, name, kind, error, to) => {
  (spans[service + ' ' + version] ??= []).push({ traceId: tr, spanId: tr.slice(0, 15) + no.toString(16), ...(to && { attributes: Object.entries(to).map(([key, v]) => ({ key, value: { stringValue: v } })) }), ...(parent && { parentSpanId: tr.slice(0, 15) + parent.toString(16) }), name, kind, startTimeUnixNano: ns(t), endTimeUnixNano: ns(t + ms), ...(error && { status: { code: 2, message: error } }) })
  steps++
}
const steps3 = (tr, t, total, v, error, inner) => {
  step(tr, 1, 0, t, total, 'gateway', '2.1.0', 'POST /checkout', 2, error); step(tr, 5, 1, t + 4, total - 9, 'gateway', '2.1.0', 'POST checkout', 3, error, { 'server.address': 'checkout' }); step(tr, 2, 5, t + 6, total - 12, 'checkout', v, 'Checkout', 2, inner)
  step(tr, 6, 2, t + 9, 6, 'checkout', v, 'SELECT carts', 3, '', { 'db.system.name': 'postgresql', 'db.namespace': 'shop' }); step(tr, 7, 2, t + 16, 13, 'checkout', v, 'POST inventory', 3, '', { 'server.address': 'inventory' }); step(tr, 3, 7, t + 18, 9, 'inventory', '0.9.4', 'Reserve items', 2)
  step(tr, 8, 3, t + 20, 3, 'inventory', '0.9.4', 'DECR stock', 3, '', { 'db.system.name': 'redis', 'server.address': 'stock-cache' })
}
const log = (t, service, level, mt, props = {}, x) => {
  const e = { '@t': new Date(t).toISOString(), '@mt': mt, '@l': level, Service: service, Env: 'prod', Host: `${service}-${1 + Math.floor(rnd() * 2)}`, ...props }
  if (x) e['@x'] = x
  batch.push(e)
}
const net = (type, msg, frame) => `${type}: ${msg}\n   at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)\n   at ${frame}\n   at Shop.Checkout.CheckoutEndpoint.Handle(CheckoutRequest r) in /src/Checkout/CheckoutEndpoint.cs:line 58`
for (let t = start; t < now; t += 60e3 / Number(rpm)) {
  const day = 0.55 + 0.45 * Math.sin(((t / 3600e3) % 24) / 24 * 2 * Math.PI - 1.2)
  if (rnd() > day) continue
  const tr = hex(32), order = 10000 + Math.floor(rnd() * 90000), after = t > deployAt, v = after ? '1.5.0' : '1.4.2', c = { Version: v, Commit: after ? '9f2c1ab40de1' : '77d0e13b9c55', '@tr': tr }
  const user = `user${Math.floor(rnd() * 900)}@example.com`
  log(t, 'gateway', 'Information', 'HTTP {Method} {Path} started', { Method: 'POST', Path: '/checkout', '@tr': tr, Version: '2.1.0' })
  log(t + 8, 'checkout', 'Information', 'Checkout started for order {OrderId} by {Email}', { OrderId: order, Email: user, ...c })
  if (rnd() < 0.3) log(t + 14, 'checkout', 'Debug', 'Cart loaded with {Items} items', { Items: 1 + Math.floor(rnd() * 9), ...c })
  log(t + 25, 'inventory', 'Information', 'Reserved {Items} items for order {OrderId}', { Items: 2, OrderId: order, '@tr': tr, Version: '0.9.4' })
  if (rnd() < 0.02) log(t + 28, 'inventory', 'Warning', 'Stock is low for {Sku}: {Left} left', { Sku: `SKU-${Math.floor(rnd() * 200)}`, Left: Math.floor(rnd() * 5), '@tr': tr, Version: '0.9.4' })
  const coupon = rnd() < 0.18
  if (after && coupon) {
    log(t + 40, 'checkout', 'Error', 'Coupon could not be applied to order {OrderId}', { OrderId: order, CouponCode: pick(['WINTER', 'HELLO10', 'VIP']), ...c }, net('System.NullReferenceException', 'Object reference not set to an instance of an object.', 'Shop.Checkout.CartService.ApplyCoupon(Cart cart, String code) in /src/Checkout/CartService.cs:line 142'))
    log(t + 55, 'gateway', 'Error', 'HTTP {Method} {Path} responded {StatusCode} in {Elapsed} ms', { Method: 'POST', Path: '/checkout', StatusCode: 500, Elapsed: Math.round(55 + rnd() * 20), '@tr': tr, Version: '2.1.0' })
    steps3(tr, t, 57, v, 'HTTP 500', 'NullReferenceException')
    continue
  }
  const slow = rnd() < 0.015, pay = slow ? Math.round(5000 + rnd() * 900) : Math.round(90 + rnd() * 160)
  if (slow) log(t + pay, 'payment', 'Error', 'Bank {Bank} did not answer in {Elapsed} ms', { Bank: pick(['north', 'south']), Elapsed: pay, '@tr': tr, Version: '3.0.1' }, 'System.TimeoutException: The operation has timed out.\n   at Shop.Payment.BankClient.Charge(Order o) in /src/Payment/BankClient.cs:line 77')
  else log(t + pay, 'payment', 'Information', 'Charged {Amount} for order {OrderId} in {Elapsed} ms', { Amount: +(rnd() * 300).toFixed(2), OrderId: order, Elapsed: pay, '@tr': tr, Version: '3.0.1' })
  log(t + pay + 20, 'gateway', slow ? 'Warning' : 'Information', 'HTTP {Method} {Path} responded {StatusCode} in {Elapsed} ms', { Method: 'POST', Path: '/checkout', StatusCode: slow ? 502 : 200, Elapsed: pay + 20, '@tr': tr, Version: '2.1.0' })
  steps3(tr, t, pay + 20, v, slow && 'HTTP 502'); step(tr, 9, 2, t + 31, pay - 22, 'checkout', v, 'POST payment', 3, slow && 'HTTP 504', { 'server.address': 'payment' }); step(tr, 4, 9, t + 34, pay - 27, 'payment', '3.0.1', 'Charge card', 2, slow && 'TimeoutException')
  step(tr, 10, 4, t + 38, pay - 34, 'payment', '3.0.1', 'POST /charge', 3, slow && 'TimeoutException', { 'server.address': 'bank.example' })
  if (batch.length > 5000) await flush()
}
await flush()
await fetch(url + '/api/deploys', { method: 'POST', headers: { 'x-api-key': key, 'content-type': 'application/json' }, body: JSON.stringify({ service: 'checkout', env: 'prod', version: '1.5.0', commit: '9f2c1ab40de1', previousCommit: '77d0e13b9c55', time: new Date(deployAt).toISOString(), message: 'Percentage coupons', files: ['src/Checkout/CartService.cs', 'src/Checkout/CouponRules.cs', 'tests/CouponTests.cs'] }) }).then(async (r) => { if (!r.ok) throw new Error('deploy ' + r.status + await r.text()) })
console.log(`${sent} lines and ${steps} trace steps sent`)
if (servers) {
  const GB = 1024 ** 3
  const hosts = [
    { name: 'web-1', os: 'Ubuntu 24.04', cpu: 0.28, cores: 8, mem: 16, used: 0.52, disk: 160, full: 0.41, net: 5.2e6, up: 41, run: { gateway: [0.42, 0.6], checkout: [0.61, 1.4] } },
    { name: 'web-2', os: 'Ubuntu 24.04', cpu: 0.24, cores: 8, mem: 16, used: 0.49, disk: 160, full: 0.39, net: 4.7e6, up: 41, run: { gateway: [0.38, 0.6], inventory: [0.22, 0.8] } },
    { name: 'pay-1', os: 'Debian 13', cpu: 0.12, cores: 4, mem: 8, used: 0.44, disk: 80, full: 0.33, net: 0.9e6, up: 12, run: { payment: [0.18, 0.9] } },
    { name: 'db-1', os: 'Debian 13', cpu: 0.35, cores: 16, mem: 64, used: 0.78, disk: 900, full: 0.87, net: 7.5e6, up: 126, run: { postgres: [2.1, 38], redis: [0.15, 3.1] } },
  ]
  const attrs = (o) => Object.entries(o).map(([key, v]) => ({ key, value: { stringValue: String(v) } }))
  const gauge = (name, unit, points) => ({ name, unit, gauge: { dataPoints: points.map(([t, v, a = {}]) => ({ timeUnixNano: ns(t), asDouble: v, attributes: attrs(a) })) } })
  const count = (name, unit, points) => ({ name, unit, sum: { isMonotonic: true, aggregationTemporality: 2, dataPoints: points.map(([t, v, a = {}]) => ({ timeUnixNano: ns(t), asDouble: v, attributes: attrs(a) })) } })
  const wave = (t, i) => 0.75 + 0.3 * Math.sin((((t / 3600e3) % 24) / 24) * 2 * Math.PI - 1.2) + 0.12 * Math.sin(t / 540e3 + i) + 0.06 * rnd()
  const total = (rate, t) => Math.round(rate * ((t - start) / 1000 + 9e5)) // büyüyen sayaç
  const resources = (times) => hosts.flatMap((h, i) => {
    const each = (f) => times.flatMap((t) => f(t, wave(t, i)))
    const hot = (t) => (h.name === 'web-1' && t > deployAt ? 1.7 : 1) // hatalı sürüm işlemciyi de yorar
    const cpu = (t, w) => Math.min(0.97, h.cpu * w * hot(t)), ram = (w) => h.used * (0.93 + 0.08 * w), full = (t) => h.full - 0.02 * ((now - t) / 86400e3)
    const base = { 'host.name': h.name, 'host.id': h.name, 'host.arch': 'amd64', 'os.type': 'linux', 'os.description': h.os, 'ringpine.agent.version': 'demo' }
    const machine = [
      gauge('system.cpu.utilization', '1', each((t, w) => [[t, cpu(t, w)]])),
      ...[['1m', 1], ['5m', 0.95], ['15m', 0.9]].map(([k, f]) => gauge('system.cpu.load_average.' + k, '1', each((t, w) => [[t, cpu(t, w) * h.cores * f]]))),
      gauge('system.cpu.logical.count', '1', each((t) => [[t, h.cores]])),
      gauge('system.memory.limit', 'By', each((t) => [[t, h.mem * GB]])),
      gauge('system.memory.utilization', '1', each((t, w) => [[t, ram(w)]])),
      gauge('system.memory.usage', 'By', each((t, w) => [[t, ram(w) * h.mem * GB, { state: 'used' }], [t, (1 - ram(w)) * 0.4 * h.mem * GB, { state: 'free' }], [t, (1 - ram(w)) * 0.6 * h.mem * GB, { state: 'cached' }]])),
      gauge('system.filesystem.utilization', '1', each((t) => [[t, full(t), { mountpoint: '/' }]])),
      gauge('system.filesystem.usage', 'By', each((t) => [[t, full(t) * h.disk * GB, { mountpoint: '/', device: 'sda1', state: 'used' }], [t, (1 - full(t)) * h.disk * GB, { mountpoint: '/', device: 'sda1', state: 'free' }]])),
      count('system.disk.io', 'By', each((t) => [[t, total(h.net * 0.6, t), { device: 'sda', direction: 'read' }], [t, total(h.net * 1.1, t), { device: 'sda', direction: 'write' }]])),
      count('system.network.io', 'By', each((t) => [[t, total(h.net, t), { device: 'eth0', direction: 'receive' }], [t, total(h.net * 1.4, t), { device: 'eth0', direction: 'transmit' }]])),
      gauge('system.uptime', 's', each((t) => [[t, h.up * 86400 + (t - start) / 1000]])),
      gauge('hw.temperature', 'Cel', each((t, w) => [[t, 38 + 26 * cpu(t, w), { name: 'cpu' }]])),
    ]
    const boxes = Object.entries(h.run).map(([name, [cores, gb]]) => ({
      resource: { attributes: attrs({ ...base, 'service.name': name, 'container.name': name, 'container.id': (name + h.name).split('').map((x) => x.charCodeAt(0).toString(16)).join('').slice(0, 12), 'container.image.name': name === 'postgres' || name === 'redis' ? name + ':latest' : 'shop/' + name }) },
      scopeMetrics: [{ metrics: [
        gauge('container.cpu.utilization', '1', each((t, w) => [[t, cores * w * hot(t)]])), gauge('container.memory.usage', 'By', each((t, w) => [[t, gb * (0.9 + 0.1 * w) * GB]])), gauge('container.memory.limit', 'By', each((t) => [[t, gb * 1.5 * GB]])),
        count('container.network.io', 'By', each((t) => [[t, total(h.net * 0.4, t), { direction: 'receive' }], [t, total(h.net * 0.5, t), { direction: 'transmit' }]])),
        gauge('container.uptime', 's', each((t) => [[t, 6 * 86400 + (t - start) / 1000]])), gauge('container.restarts', '1', each((t) => [[t, 0]])), gauge('container.state', '1', each((t) => [[t, 1, { state: 'running', health: 'healthy' }]])),
      ] }],
    }))
    return [{ resource: { attributes: attrs({ ...base, 'service.name': 'host' }) }, scopeMetrics: [{ metrics: machine }] }, ...boxes]
  })
  const send = async (times) => {
    const r = await fetch(url + '/v1/metrics', { method: 'POST', headers: { 'x-api-key': key, 'content-type': 'application/json' }, body: JSON.stringify({ resourceMetrics: resources(times) }) })
    if (!r.ok) throw new Error(`${r.status} ${await r.text()}`)
  }
  const past = []; for (let t = start; t < now; t += 60e3) past.push(t)
  while (past.length) await send(past.splice(0, 60))
  console.log(`${hosts.length} servers sent; their data keeps coming until you stop this with Ctrl+C`)
  for (;;) { await send([Date.now()]).catch((e) => console.error(String(e))); await new Promise((r) => setTimeout(r, 15e3)) }
}
