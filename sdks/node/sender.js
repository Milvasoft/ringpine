import { gzip } from 'node:zlib'
import { promisify } from 'node:util'
import { hostname } from 'node:os'
import { writeSync } from 'node:fs'
import { randomUUID } from 'node:crypto'

const zip = promisify(gzip)
const PREFIX = 'RINGPINE'
const MAX_BYTES = 1_000_000

/** Queues lines and sends them in the background. Rules: sdks/SPEC.md */
export class Sender {
  constructor({ url, key, service, env, version, commit, queueLimit = 10_000, batchSize = 500, periodMs = 2000, closeMs = 5000 }) {
    if (!url) throw new Error('url is required')
    const e = process.env
    this.url = url.replace(/\/+$/, '') + '/ingest'
    this.key = key ?? ''
    this.o = { queueLimit, batchSize, periodMs, closeMs }
    this.common = clean({
      service: service ?? e.npm_package_name, env: env ?? e[PREFIX + '_ENV'] ?? e.NODE_ENV,
      version: version ?? e[PREFIX + '_VERSION'] ?? e.npm_package_version, commit: commit ?? e[PREFIX + '_COMMIT'], host: hostname(),
    })
    this.queue = []
    this.dropped = 0
    this.reported = 0
    this.pending = 0 // taken from the queue, no answer yet
    this.closed = false
    this.running = null
    this.timer = null
    this.stop = new AbortController()
    // Nothing else is left to do in the process: send the rest, but do not keep it alive for ever.
    this.onExit = () => { if (this.queue.length || this.running) this.close() }
    process.on('beforeExit', this.onExit)
    // process.exit() leaves no time to send: at least say what is lost.
    this.onEnd = () => this.sayLost()
    process.on('exit', this.onEnd)
  }

  /** `front`: our own note about lost lines; it must fit even when the queue is full. */
  send(event, front) {
    if (this.closed) return
    if (!front && this.queue.length >= this.o.queueLimit) { this.dropped++; return }
    let line
    try { line = JSON.stringify({ ...this.common, ...event }, safe()) } catch (e) { this.dropped++; this.complain(e.message); return }
    if (front) this.queue.unshift(line); else this.queue.push(line)
    if (this.queue.length >= this.o.batchSize) this.kick()
    // unref: a waiting batch must not keep a finished script alive; beforeExit sends it.
    else this.timer ??= setTimeout(() => { this.timer = null; this.kick() }, this.o.periodMs).unref()
  }

  kick() {
    clearTimeout(this.timer); this.timer = null
    this.running ??= this.drain().finally(() => { this.running = null; if (this.queue.length && !this.aborted) this.kick() })
    return this.running
  }

  async drain() {
    while (this.queue.length && !this.aborted) {
      let bytes = 0, n = 0
      while (n < this.queue.length && n < this.o.batchSize && bytes < MAX_BYTES) bytes += this.queue[n++].length
      this.pending = n
      await this.deliver(this.queue.splice(0, n))
      if (this.dropped > this.reported && !this.closed && !this.complained) {
        const lost = this.dropped - this.reported
        this.reported = this.dropped
        this.send({ '@t': new Date().toISOString(), '@l': 'warn', '@m': `${lost} log lines were dropped before they could be sent`, '@mt': '{Dropped} log lines were dropped before they could be sent', Dropped: lost, logger: PREFIX.toLowerCase() }, true)
      }
    }
  }

  async deliver(lines) {
    const id = randomUUID() // the server drops a second copy of the same batch
    let wait = 500
    for (;;) {
      if (this.aborted) { this.settle(lines.length, true); return }
      let after = 0
      try {
        const r = await fetch(this.url, { method: 'POST', headers: { 'content-type': 'application/vnd.serilog.clef', 'content-encoding': 'gzip', 'x-api-key': this.key, 'x-batch-id': id }, body: await zip(lines.join('\n'), { level: 1 }), signal: AbortSignal.any([AbortSignal.timeout(30_000), this.stop.signal]) })
        const text = await r.text().catch(() => '')
        if (r.ok) { this.settle(lines.length); this.complained = false; return }
        if (r.status === 413 && lines.length > 1) { const h = lines.length >> 1; await this.deliver(lines.slice(0, h)); await this.deliver(lines.slice(h)); return }
        if (r.status >= 400 && r.status < 500 && r.status !== 408 && r.status !== 429) { this.settle(lines.length, true); this.complain(`the server refused ${lines.length} log lines: ${r.status} ${text}`); return }
        after = Number(r.headers.get('retry-after')) * 1000 || 0
        this.complain(`server answered ${r.status}; will keep trying`)
      } catch (e) { if (this.aborted) continue; this.complain(`cannot reach ${this.url}: ${e.cause?.message ?? e.message}; will keep trying`) }
      const ms = after || wait
      await this.sleep(this.closed ? Math.min(ms, 500) : ms)
      wait = Math.min(wait * 2, 30_000)
    }
  }

  settle(n, lost) { this.pending -= n; if (lost) this.dropped += n }

  sleep(ms) { return new Promise((done) => { const t = setTimeout(done, ms); if (!this.closed) t.unref(); this.wakeUp = () => { clearTimeout(t); done() } }) }

  /** Resolves to true when everything queued so far was handled in time. */
  async flush(ms = this.o.closeMs) {
    let t
    const late = new Promise((r) => { t = setTimeout(() => r(false), ms) })
    const all = (async () => { while ((this.queue.length || this.running) && !this.aborted) await this.kick(); return true })()
    try { return await Promise.race([all, late]) } finally { clearTimeout(t) }
  }

  async close() {
    if (this.closed) return
    this.closed = true
    process.off('beforeExit', this.onExit)
    this.wakeUp?.()
    if (!(await this.flush())) { this.aborted = true; this.dropped += this.queue.length; this.queue = []; this.sayLost(); this.stop.abort(); this.wakeUp?.() } else this.sayLost()
  }

  /** Once, at the end: lines that nobody will see in the UI, not even as a number. */
  sayLost() {
    process.off('exit', this.onEnd)
    const lost = this.dropped - this.reported + this.queue.length + this.pending
    if (lost > 0) this.say(`${lost} log lines were not delivered before the application closed`)
  }

  complain(text) { if (this.complained) return; this.complained = true; this.say(text) }

  say(text) { try { writeSync(2, `[${PREFIX.toLowerCase()}] ${text}\n`) } catch { /* no stderr */ } }
}

export function errorText(e) {
  if (!(e instanceof Error) && !(e && typeof e === 'object' && e.stack)) return e == null ? undefined : String(e)
  let s = e.stack || `${e.name}: ${e.message}`
  for (let c = e.cause, i = 0; c && i < 8; c = c.cause, i++) s += `\nCaused by: ${c.stack ?? c}`
  return s
}

const clean = (o) => Object.fromEntries(Object.entries(o).filter(([, v]) => v != null && v !== ''))

/** Survives circular objects, BigInt and nested errors. */
function safe() {
  const path = []
  return function (k, v) {
    if (typeof v === 'bigint') return v.toString()
    if (v instanceof Error) return errorText(v)
    if (v && typeof v === 'object') { while (path.length && path.at(-1) !== this) path.pop(); if (path.includes(v)) return '[circular]'; path.push(v) }
    return v
  }
}

let otel
try { otel = await import('@opentelemetry/api') } catch { /* optional */ }
export function activeSpan() { const c = otel?.trace?.getActiveSpan?.()?.spanContext(); return c?.traceId ? { '@tr': c.traceId, '@sp': c.spanId } : {} }

/** "Order {OrderId} created" + { OrderId: 1 } */
export const render = (t, p) => (p ? t.replace(/\{@?\$?([\w.]+)[^}]*\}/g, (m, k) => (p[k] === undefined ? m : typeof p[k] === 'object' ? JSON.stringify(p[k], safe()) : String(p[k]))) : t)
