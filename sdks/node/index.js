import { Sender, activeSpan, errorText, render } from './sender.js'

const LEVELS = ['trace', 'debug', 'info', 'warn', 'error', 'fatal']

export function createLogger(options) {
  const sender = new Sender(options)
  const min = Math.max(0, LEVELS.indexOf(options.level ?? 'trace'))
  const make = (bound) => {
    const log = {
      child: (props) => make({ ...bound, ...props }),
      flush: (ms) => sender.flush(ms),
      close: () => sender.close(),
      get dropped() { return sender.dropped },
    }
    LEVELS.forEach((level, i) => {
      log[level] = (message, props, error) => {
        if (i < min) return
        if (message instanceof Error) { error = message; message = error.message }
        if (props instanceof Error) { error = props; props = undefined }
        const all = { ...bound, ...props }, m = String(message)
        sender.send({ '@t': new Date().toISOString(), '@l': level, '@m': render(m, all), ...(m.includes('{') ? { '@mt': m } : {}), ...(error ? { '@x': errorText(error) } : {}), ...activeSpan(), ...all })
      }
    })
    return log
  }
  return make({})
}
