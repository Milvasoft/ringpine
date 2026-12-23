import Transport from 'winston-transport'
import { Sender, activeSpan, errorText } from './sender.js'

const LEVELS = { silly: 'trace', verbose: 'debug', debug: 'debug', http: 'info', info: 'info', notice: 'info', warn: 'warn', warning: 'warn', error: 'error', crit: 'fatal', alert: 'fatal', emerg: 'fatal' }

export class RingpineTransport extends Transport {
  constructor(options) { super(options); this.sender = new Sender(options) }

  log(info, done) {
    const { level, message, stack, timestamp, ...rest } = info
    // With format.errors() winston puts the stack on the line itself; otherwise look for an Error among the fields.
    const key = Object.keys(rest).find((k) => rest[k] instanceof Error), error = stack ?? (key && errorText(rest[key]))
    if (key) delete rest[key]
    this.sender.send({ '@t': new Date().toISOString(), '@l': LEVELS[info[Symbol.for('level')] ?? level] ?? 'info', '@m': String(message), ...(error ? { '@x': error } : {}), ...activeSpan(), ...rest })
    done()
  }

  _final(done) { this.sender.close().then(() => done(), done) }
}
