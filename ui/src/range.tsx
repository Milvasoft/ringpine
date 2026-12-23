import { useCallback, useState } from 'react'
import { t, when, type Key } from './i18n'
import { setParams, useRange } from './lib'
import { useLinger } from './motion'
import { Field, Icon, useDismiss } from './ui'

const PRESETS = ['15m', '1h', '6h', '24h', '7d', '30d']
export const local = (d: Date) => { const p = (n: number) => String(n).padStart(2, '0'); return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}` }
export function parse(s: string) { const m = /^(\d{4})-(\d\d?)-(\d\d?)(?:[ T](\d\d?):(\d\d)(?::(\d\d))?)?$/.exec(s.trim()); if (!m) return null; const d = new Date(+m[1], +m[2] - 1, +m[3], +(m[4] ?? 0), +(m[5] ?? 0), +(m[6] ?? 0)); return isNaN(+d) || d.getMonth() !== +m[2] - 1 ? null : d }

/** Zaman aralığı seçici. Hazır aralıklar ve elle yazılan başlangıç/bitiş. */
export function RangePicker({ fallback = '1h', tour }: { fallback?: string; tour: string }) {
  const r = useRange(fallback)
  const [open, setOpen] = useState(false)
  const close = useCallback(() => setOpen(false), [])
  const ref = useDismiss(open, close), pop = useLinger(open)
  const [a, setA] = useState(''), [b, setB] = useState(''), [err, setErr] = useState('')
  const preset = PRESETS.includes(r.from) && !r.to
  const toggle = () => { const h = { m: 60e3, h: 3600e3, d: 86400e3 }[r.from.slice(-1)]; setA(local(preset || h || !r.from ? new Date(Date.now() - (parseInt(r.from) || 1) * (h ?? 3600e3)) : new Date(r.from))); setB(local(r.to ? new Date(r.to) : new Date())); setErr(''); setOpen(!open) }
  const apply = () => { const f = parse(a), e = parse(b); if (!f || !e) return setErr(t('badTime')); if (f >= e) return setErr(t('rangeOrder')); setParams({ from: f.toISOString(), to: e.toISOString(), cursor: null }); close() }
  return (
    <div className="select" ref={ref}>
      <button className="btn" data-tour={tour} aria-haspopup="dialog" aria-expanded={open} onClick={toggle}><span>{preset ? t(`range.${r.from}` as Key) : r.to ? `${when(r.from)} – ${when(r.to)}` : r.from || t('custom')}</span><Icon n="down" s={14} /></button>
      {pop.shown && <div className={'pop right' + (pop.out ? ' out' : '')} inert={pop.out} style={{ width: 290, maxHeight: 'none', zIndex: 35 }} role="dialog" aria-label={t('custom')}>
        {PRESETS.map((p) => <button key={p} className="opt" aria-pressed={preset && r.from === p} onClick={() => { setParams({ from: p === fallback ? null : p, to: null }); close() }}>{t(`range.${p}` as Key)}{preset && r.from === p && <span className="check"><Icon n="check" s={14} /></span>}</button>)}
        <form className="stack" style={{ padding: 10, borderTop: '1px solid var(--line)', marginTop: 5 }} onSubmit={(e) => { e.preventDefault(); apply() }}>
          <Field label={t('from')} tip={`${t('localTime')}. ${t('badTime')}`}>{(id) => <input id={id} className="input mono" value={a} onChange={(e) => setA(e.target.value)} />}</Field>
          <Field label={t('to')} error={err}>{(id) => <input id={id} className="input mono" value={b} onChange={(e) => setB(e.target.value)} />}</Field>
          <button className="btn primary">{t('apply')}</button>
        </form>
      </div>}
    </div>
  )
}
