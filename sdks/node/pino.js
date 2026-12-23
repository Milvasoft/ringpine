import build from 'pino-abstract-transport'
import { Sender } from './sender.js'

const LEVEL = (n) => (n < 20 ? 'trace' : n < 30 ? 'debug' : n < 40 ? 'info' : n < 50 ? 'warn' : n < 60 ? 'error' : 'fatal')

/** pino transport: runs in pino's worker thread. */
export default function (options) {
  const sender = new Sender(options)
  return build(async (source) => {
    for await (const { level, time, msg, err, pid, hostname, name, trace_id, span_id, ...rest } of source)
      sender.send({ '@t': new Date(time ?? Date.now()).toISOString(), '@l': typeof level === 'number' ? LEVEL(level) : level, '@m': msg ?? err?.message ?? '', ...(err ? { '@x': err.stack ?? `${err.type}: ${err.message}` } : {}), ...(trace_id ? { '@tr': trace_id, '@sp': span_id } : {}), ...(name ? { logger: name } : {}), ...rest })
  }, { close: () => sender.close() })
}
