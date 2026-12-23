const LEVELS = ['trace', 'debug', 'info', 'warn', 'error', 'fatal']
const text = (e) => (e && e.stack ? (e.stack.includes(e.message) ? e.stack : `${e.name}: ${e.message}\n${e.stack}`) : e == null ? undefined : String(e))
const render = (t, p) => t.replace(/\{([\w.]+)[^}]*\}/g, (m, k) => (p[k] === undefined ? m : typeof p[k] === 'object' ? JSON.stringify(p[k]) : String(p[k])))

export function init({ url, key, service, env, version, commit, level = 'info', captureErrors = true, periodMs = 3000, queueLimit = 1000, batchSize = 100 }) {
  const target = url.replace(/\/+$/, '') + '/ingest', common = { service, env, version, commit }
  const newId = () => Array.from(crypto.getRandomValues(new Uint8Array(8)), (b) => b.toString(16).padStart(2, '0')).join('')
  const session = newId()
  let queue = [], retry, timer, busy = false, waiting = false, dropped = 0, wait = 500, captured = 0
  const min = LEVELS.indexOf(level)

  function add(level, message, props, error, note) {
    if (LEVELS.indexOf(level) < min) return
    if (message instanceof Error) { error = message; message = error.message }
    if (props instanceof Error) { error = props; props = undefined }
    if (queue.length + (retry?.lines.length ?? 0) >= queueLimit && !note) { dropped++; return }
    const m = String(message)
    let line
    try { line = JSON.stringify({ '@t': new Date().toISOString(), '@l': level, '@m': render(m, props ?? {}), '@mt': m.includes('{') ? m : undefined, '@x': text(error), ...common, Session: session, Page: location.origin + location.pathname, ...props }) } catch { dropped++; return }
    queue.push(line)
    if (waiting || busy) return // the retry timer or the running request goes on with the queue
    if (queue.length >= batchSize) flush(); else timer ??= setTimeout(flush, periodMs)
  }

  async function flush() {
    clearTimeout(timer); timer = undefined; waiting = false
    if (busy || !(retry || queue.length)) return
    busy = true
    const { id, lines: batch } = retry ?? { id: newId(), lines: queue.splice(0, batchSize) }
    retry = undefined
    let again = 0
    try {
      const r = await fetch(target, { method: 'POST', headers: { 'content-type': 'application/json', 'x-api-key': key, 'x-batch-id': id }, body: batch.join('\n') })
      if (r.ok) {
        wait = 500
        if (dropped) { const n = dropped; dropped = 0; add('warn', '{Dropped} log lines were dropped before they could be sent', { Dropped: n }, undefined, true) }
        if (queue.length) again = 1
      } else if (r.status === 408 || r.status === 429 || r.status >= 500) again = -1
      else { dropped += batch.length; if (queue.length) again = 1; console.warn(`[ringpine] the server refused ${batch.length} log lines: ${r.status}`) }
    } catch { again = -1 }
    busy = false
    if (again < 0) { retry = { id, lines: batch }; waiting = true; timer = setTimeout(flush, wait); wait = Math.min(wait * 2, 30000) } else if (again) flush(); else if (queue.length) timer = setTimeout(flush, periodMs)
  }

  // The page may close at any moment: keepalive lets the request finish. Browsers allow 64 KB for it.
  function leave() {
    if (document.visibilityState !== 'hidden') return
    if (retry && !busy) { const { id, lines } = retry; fetch(target, { method: 'POST', keepalive: true, headers: { 'content-type': 'application/json', 'x-api-key': key, 'x-batch-id': id }, body: lines.join('\n') }).then((r) => { if (r.ok && retry?.id === id) retry = undefined }).catch(() => {}) }
    if (!queue.length) return
    let size = 0, n = 0
    while (n < queue.length && size + queue[n].length * 2 < 60000) size += queue[n++].length * 2
    const batch = queue.splice(0, n)
    if (batch.length) fetch(target, { method: 'POST', keepalive: true, headers: { 'content-type': 'application/json', 'x-api-key': key, 'x-batch-id': newId() }, body: batch.join('\n') }).catch(() => { queue = batch.concat(queue) })
  }
  document.addEventListener('visibilitychange', leave)

  const onError = (e) => { if (e.error && captured++ < 50) add('error', e.message, { Uncaught: true }, e.error) }
  const onReject = (e) => { if (captured++ < 50) add('error', 'Unhandled rejection: ' + (e.reason?.message ?? e.reason), { Uncaught: true }, e.reason) }
  if (captureErrors) { addEventListener('error', onError); addEventListener('unhandledrejection', onReject) }

  const log = { flush, close() { document.removeEventListener('visibilitychange', leave); removeEventListener('error', onError); removeEventListener('unhandledrejection', onReject); return flush() } }
  for (const l of LEVELS) log[l] = (m, p, e) => add(l, m, p, e)
  return log
}
