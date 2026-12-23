import { bytes, fine, num, short, sizes, t } from './i18n'

export interface Metric { name: string; service: string; kind: string; unit: string }

export const dur = (ms: number) => (ms >= 10_000 ? `${num(ms / 1000)} s` : `${ms < 10 ? num(Math.round(ms * 10) / 10) : num(Math.round(ms))} ms`)

/** Metriğin birimine göre yazım. "/min": sayaçlar dakikadaki artış olarak ölçülür. */
export function withUnit(v: number, m: { source: string }, unit: string) {
  if (m.source === 'duration') return dur(v)
  if (m.source === 'logs') return v >= 1e6 ? short(v) : num(v)
  const rate = unit.endsWith('/min'), u = (rate ? unit.slice(0, -4) : unit).replace(/^\{(.*)\}$/, '$1').replace(/^1$/, '')
  const s = u === 'By' ? bytes(v) : u === 'ms' ? dur(v) : (Math.abs(v) >= 1e6 ? short(v) : fine(v)) + (u ? (u === '%' ? '%' : ' ' + u) : '')
  return rate ? `${s} ${t('perMinute')}` : s
}
export const unitOf = (m?: Metric) => (m ? m.unit + (m.kind === 'counter' || m.kind === 'delta' ? '/min' : '') : '')

/** Sınır yazılırken kullanılan birim: bayt sayan metriklerde kimse 350000000 yazmasın diye MB. */
export function typed(unit: string): { scale: number; label: string } {
  const rate = unit.endsWith('/min'), u = (rate ? unit.slice(0, -4) : unit).replace(/^\{(.*)\}$/, '$1').replace(/^1$/, '')
  return { scale: u === 'By' ? 1e6 : 1, label: [u === 'By' ? sizes()[2] : u, rate && t('perMinute')].filter(Boolean).join(' ') }
}
