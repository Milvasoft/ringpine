// Shared scenario, see sdks/e2e/run.mjs
import { once } from 'node:events'
const [, , kind, url, key, service, run, count] = process.argv, n = +count, o = { url, key, service, env: 'e2e', version: '1.0.0' }
function failingPayment() { throw new TypeError('card was refused') }
let boom
try { failingPayment() } catch (e) { boom = e }
if (kind === 'node') {
  const { createLogger } = await import('./index.js')
  const log = createLogger(o).child({ Run: run })
  for (let i = 0; i < n; i++) log.info('Order {OrderId} created', { OrderId: i })
  log.warn('Stock is low for {Sku}', { Sku: 'SKU-1' })
  log.error('Payment failed for {OrderId}', { OrderId: 7 }, boom)
  await log.close()
} else if (kind === 'pino') {
  const { default: pino } = await import('pino')
  const t = pino.transport({ target: new URL('./pino.js', import.meta.url).href, options: o }), log = pino({ base: { Run: run } }, t)
  for (let i = 0; i < n; i++) log.info({ OrderId: i }, `Order ${i} created`)
  log.warn({ Sku: 'SKU-1' }, 'Stock is low for SKU-1')
  log.error({ err: boom, OrderId: 7 }, 'Payment failed for 7')
  // nothing to close: pino ends its transports when the process exits
} else if (kind === 'winston') {
  const { default: winston } = await import('winston')
  const { RingpineTransport } = await import('./winston.js')
  const log = winston.createLogger({ defaultMeta: { Run: run }, transports: [new RingpineTransport(o)] })
  for (let i = 0; i < n; i++) log.info(`Order ${i} created`, { OrderId: i })
  log.warn('Stock is low for SKU-1', { Sku: 'SKU-1' })
  log.error('Payment failed for 7', { OrderId: 7, error: boom })
  const done = once(log.transports[0], 'finish'); log.end(); await done
}
