// Örnek veri: dört servis, normal trafik, bir deploy ve ondan sonra başlayan bir hata.
// Kullanım: node tools/demo.mjs http://localhost:8080 INGEST_KEY [saat=24] [dakikadaki istek=30]
const [url = 'http://localhost:18080', key = 'dev-ingest-key', hours = '24', rpm = '30'] = process.argv.slice(2)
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
// Bir isteğin adımları: gateway → checkout → (inventory, payment)
const ns = (ms) => String(BigInt(Math.round(ms * 1000)) * 1000n)
const step = (tr, no, parent, t, ms, service, version, name, kind, error) => {
  (spans[service + ' ' + version] ??= []).push({ traceId: tr, spanId: tr.slice(0, 15) + no, ...(parent && { parentSpanId: tr.slice(0, 15) + parent }), name, kind, startTimeUnixNano: ns(t), endTimeUnixNano: ns(t + ms), ...(error && { status: { code: 2, message: error } }) })
  steps++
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
    step(tr, 1, 0, t, 57, 'gateway', '2.1.0', 'POST /checkout', 2, 'HTTP 500'); step(tr, 2, 1, t + 6, 45, 'checkout', v, 'Checkout', 2, 'NullReferenceException'); step(tr, 3, 2, t + 18, 9, 'inventory', '0.9.4', 'Reserve items', 2)
    continue
  }
  const slow = rnd() < 0.015, pay = slow ? Math.round(5000 + rnd() * 900) : Math.round(90 + rnd() * 160)
  if (slow) log(t + pay, 'payment', 'Error', 'Bank {Bank} did not answer in {Elapsed} ms', { Bank: pick(['north', 'south']), Elapsed: pay, '@tr': tr, Version: '3.0.1' }, 'System.TimeoutException: The operation has timed out.\n   at Shop.Payment.BankClient.Charge(Order o) in /src/Payment/BankClient.cs:line 77')
  else log(t + pay, 'payment', 'Information', 'Charged {Amount} for order {OrderId} in {Elapsed} ms', { Amount: +(rnd() * 300).toFixed(2), OrderId: order, Elapsed: pay, '@tr': tr, Version: '3.0.1' })
  log(t + pay + 20, 'gateway', slow ? 'Warning' : 'Information', 'HTTP {Method} {Path} responded {StatusCode} in {Elapsed} ms', { Method: 'POST', Path: '/checkout', StatusCode: slow ? 502 : 200, Elapsed: pay + 20, '@tr': tr, Version: '2.1.0' })
  step(tr, 1, 0, t, pay + 20, 'gateway', '2.1.0', 'POST /checkout', 2, slow && 'HTTP 502'); step(tr, 2, 1, t + 6, pay + 8, 'checkout', v, 'Checkout', 2); step(tr, 3, 2, t + 18, 9, 'inventory', '0.9.4', 'Reserve items', 2); step(tr, 4, 2, t + 34, pay - 26, 'payment', '3.0.1', 'Charge card', 3, slow && 'TimeoutException')
  if (batch.length > 5000) await flush()
}
await flush()
await fetch(url + '/api/deploys', { method: 'POST', headers: { 'x-api-key': key, 'content-type': 'application/json' }, body: JSON.stringify({ service: 'checkout', env: 'prod', version: '1.5.0', commit: '9f2c1ab40de1', previousCommit: '77d0e13b9c55', time: new Date(deployAt).toISOString(), message: 'Percentage coupons', files: ['src/Checkout/CartService.cs', 'src/Checkout/CouponRules.cs', 'tests/CouponTests.cs'] }) }).then(async (r) => { if (!r.ok) throw new Error('deploy ' + r.status + await r.text()) })
console.log(`${sent} lines and ${steps} trace steps sent`)
