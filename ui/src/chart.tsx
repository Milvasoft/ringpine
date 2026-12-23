import { useEffect, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { clock, day, num, short, t, when } from './i18n'
import type { Histogram, Level, Pattern } from './lib'
import { Count } from './motion'
import { Icon } from './ui'

function useWidth() {
  const ref = useRef<HTMLDivElement>(null)
  const [w, set] = useState(0)
  useEffect(() => { const o = new ResizeObserver((e) => set(e[0].contentRect.width)); if (ref.current) o.observe(ref.current); return () => o.disconnect() }, [])
  return [ref, w] as const
}
function ceil(n: number) { if (n <= 0) return 1; if (n <= 4) return Math.ceil(n); const p = 10 ** Math.floor(Math.log10(n)); return [1, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10].find((x) => x * p >= n)! * p }
const iso = (ms: number) => new Date(ms).toISOString()
const label = (ms: number, range: number) => (range > 36 * 3600e3 ? day(iso(ms)) : clock(iso(ms), false).slice(0, range < 10 * 60e3 ? 8 : 5))

export interface Series { key: string; name: string; color: string; values: number[]; /** Üstteki toplamda gösterilecek nokta rengi */ dot?: string; end?: string }
export interface Lane { key: string; kind: 'bars' | 'lines'; series: Series[]; height: number; fmt?: (v: number) => string; head?: ReactNode }
export interface Mark { at: number; label: string }
interface Props { times: number[]; step: number; lanes: Lane[]; onRange?: (from: number, to: number) => void; /** Verilirse sürüklemeden tıklanan dilim aralığı daraltmaz, buraya gelir */ onPick?: (at: number) => void; marks?: Mark[]; legend?: ReactNode }

/** Aynı zaman eksenini paylaşan şeritler. Her şeridin kendi ölçeği vardır; imleç kutusu ve deploy çizgisi hepsini birden keser. */
export function Lanes({ times, step, lanes, onRange, onPick, marks = [], legend }: Props) {
  const [ref, w] = useWidth()
  // Genişlik değişirken çubuklar gecikmeden yerleşir; yalnızca veri değişince kayar
  const width = useRef(0), slides = width.current === w && w > 0
  useEffect(() => { width.current = w }, [w])
  const [at, setAt] = useState<number | null>(null), [drag, setDrag] = useState<number | null>(null), [table, setTable] = useState(false)
  const heads = lanes.some((l) => l.head), beside = heads && w > 760
  const L = beside ? 200 : 0, R = lanes.some((l) => l.series.some((s) => s.end)) ? 104 : 46, n = times.length, iw = Math.max(1, w - L - R), bw = iw / Math.max(1, n), range = n * step * 1000
  const index = (e: React.MouseEvent) => { const r = e.currentTarget.getBoundingClientRect(); return Math.max(0, Math.min(n - 1, Math.floor((e.clientX - r.left) / bw))) }
  const sel = drag !== null && at !== null ? [Math.min(drag, at), Math.max(drag, at)] : null
  const seen = marks.filter((m) => n && m.at >= times[0] && m.at <= times[0] + range).sort((a, b) => a.at - b.at).map((m) => ({ ...m, x: ((m.at - times[0]) / range) * iw }))
  // Etiketler üst üste binmesin: sığmayanın yalnız çizgisi kalır, adı imleç kutusunda görünür
  let edge = -1e9
  const flags = seen.map((m) => { const half = (m.label.length * 7 + 14) / 2, x = Math.max(half, Math.min(m.x, iw + R - half)); if (x - half < edge + 4) return null; edge = x + half; return { ...m, fx: x } }).filter((m) => m !== null)
  const top = legend ? (seen.length ? 26 : 8) : 30, ticks = Math.max(2, Math.floor(iw / 90)), every = Math.max(1, Math.ceil(n / ticks))
  const near = at === null ? [] : seen.filter((m) => m.at >= times[at] && m.at < times[at] + step * 1000)
  const fmt = (l: Lane, v: number) => (l.fmt ?? num)(v)
  return (
    <div style={{ position: 'relative' }}>
      <div className={legend ? 'legend' : 'legend bare'}><div className="row wrap grow" style={{ gap: '4px 18px' }}>{legend}</div><button className="btn ghost small icon" aria-pressed={table} aria-label={table ? t('chartView') : t('tableView')} title={table ? t('chartView') : t('tableView')} onClick={() => setTable(!table)}><Icon n={table ? 'chart' : 'table'} s={14} /></button></div>
      <div className="lanes" ref={ref}>
        {table ? <div className="scroll" style={{ maxHeight: 320, overflow: 'auto', fontSize: 13 }}><table><thead><tr><th>{t('time')}</th>{lanes.flatMap((l) => l.series.map((s) => <th className="num" key={l.key + s.key}>{s.name}</th>))}</tr></thead><tbody>{times.map((x, i) => <tr key={x}><td className="nowrap">{day(iso(x))} {clock(iso(x), false)}</td>{lanes.flatMap((l) => l.series.map((s) => <td className="num" key={l.key + s.key}>{Number.isFinite(s.values[i]) ? fmt(l, s.values[i]) : ''}</td>))}</tr>)}</tbody></table></div> : w > 0 && <>
          <div style={{ height: top }} />
          {lanes.map((l, k) => <LaneRow key={l.key} l={l} times={times} slides={slides} n={n} bw={bw} iw={iw} L={L} R={R} at={at} gap={k < lanes.length - 1 ? (heads ? 32 : 10) : 0} />)}
          <div className="axis" style={{ marginLeft: L, marginRight: R }} aria-hidden="true">{times.map((x, i) => i % every === 0 && i * bw < iw - 44 && <span key={x} style={{ left: i * bw }}>{label(x, range)}</span>)}</div>
          <div style={{ position: 'absolute', left: L, width: iw, top: 0, bottom: 22, cursor: onRange ? 'crosshair' : undefined, touchAction: 'pan-y' }} role="img" aria-label={lanes.flatMap((l) => l.series.map((s) => s.name)).join(', ')}
            onMouseMove={(e) => setAt(index(e))} onMouseLeave={() => { setAt(null); setDrag(null) }} onMouseDown={(e) => { if (onRange) { e.preventDefault(); setDrag(index(e)) } }}
            onMouseUp={(e) => { if (drag !== null && onRange) { const i = index(e); if (onPick && i === drag) onPick(times[i]); else onRange(times[Math.min(drag, i)], times[Math.max(drag, i)] + step * 1000); setDrag(null) } }}>
            {at !== null && <div className="cursor" style={{ left: (sel ? sel[0] : at) * bw, width: bw * (sel ? sel[1] - sel[0] + 1 : 1), top, bottom: 0 }} />}
            {seen.map((m) => <i key={m.at + m.label} className="mark" style={{ left: m.x, top: top - 6, bottom: 0 }} />)}
            {flags.map((m) => <span key={m.at + m.label} className="flag" style={{ left: m.fx, top: 0 }}>{m.label}</span>)}
          </div>
          {at !== null && !sel && <div className="ctip" style={{ top: top + 4, ...(at > n / 2 ? { right: w - (L + at * bw) + 8 } : { left: L + (at + 1) * bw + 8 }) }}><b>{range > 86400e3 && day(iso(times[at])) + ' '}{clock(iso(times[at]), false)}</b>{lanes.flatMap((l) => l.series.map((s) => Number.isFinite(s.values[at]) && <div key={l.key + s.key}><span>{s.name}</span><span>{fmt(l, s.values[at])}</span></div>))}{near.map((m) => <div key={m.label}><span>{t('deployed')}</span><b>{m.label}</b></div>)}</div>}
        </>}
      </div>
    </div>
  )
}
function LaneRow({ l, times, slides, n, bw, iw, L, R, at, gap }: { l: Lane; times: number[]; slides: boolean; n: number; bw: number; iw: number; L: number; R: number; at: number | null; gap: number }) {
  const h = l.height, idx = Array.from({ length: n }, (_, i) => i)
  const max = ceil(Math.max(0, ...idx.map((i) => (l.kind === 'bars' ? l.series.reduce((s, x) => s + (x.values[i] || 0), 0) : Math.max(0, ...l.series.map((x) => x.values[i] || 0))))))
  const y = (v: number) => h - (v / max) * h, space = bw > 5 ? Math.min(3, bw * .22) : bw > 3 ? 1 : 0
  // Çizgi sonundaki değerler tavan yazısına ve birbirine binmesin
  let last = 6
  const ends = l.series.filter((s) => s.end).map((s) => { const v = s.values.findLast((x) => Number.isFinite(x)); return v === undefined ? null : { s, y: y(v) } }).filter((x) => x !== null).sort((a, b) => a.y - b.y).map((e) => { const p = Math.max(e.y, last + 15); last = p; return { ...e, y: p } })
  return (
    <div className="lane" style={{ gridTemplateColumns: `${L ? L + 'px ' : ''}${iw}px ${R}px`, marginBottom: gap }}>
      {l.head && <div className="lanehead" style={L ? undefined : { gridColumn: '1 / -1', position: 'relative', zIndex: 3, background: 'var(--surface)' }}>{l.head}</div>}{L > 0 && !l.head && <span />}
      <svg width={iw} height={h} aria-hidden="true">
        <line className="gridline" x1={0} x2={iw} y1={.5} y2={.5} /><line className="gridline" x1={0} x2={iw} y1={h - .5} y2={h - .5} />
        {l.kind === 'bars' && <g className={'bars' + (slides ? ' slides' : '')} style={{ '--base': h + 'px' } as CSSProperties}>{idx.map((i) => { let acc = 0; return l.series.map((s) => { const v = s.values[i]; if (!v) return null; const y1 = y(acc), y0 = Math.min(y(acc + v), y1 - 2); acc += v; return <rect key={times[i] + s.key} style={{ animationDelay: `${Math.round((i / n) * 220)}ms` }} x={i * bw + space / 2} width={Math.max(1, bw - space)} y={y0} height={y1 - y0} fill={s.color} /> }) })}</g>}
        {l.kind === 'lines' && l.series.map((s) => { let d = '', pen = false; s.values.forEach((v, i) => { if (!Number.isFinite(v)) { pen = false; return } d += `${pen ? 'L' : 'M'}${((i + .5) * bw).toFixed(1)} ${y(v).toFixed(1)}`; pen = true }); return <g key={s.key}><path className="draw" pathLength={1} d={d} fill="none" stroke={s.color} strokeWidth="2" strokeLinejoin="round" strokeLinecap="round" />{s.values.map((v, i) => Number.isFinite(v) && !Number.isFinite(s.values[i - 1]) && !Number.isFinite(s.values[i + 1]) && <circle key={i} cx={(i + .5) * bw} cy={y(v)} r="3" fill={s.color} />)}{at !== null && Number.isFinite(s.values[at]) && <circle cx={(at + .5) * bw} cy={y(s.values[at])} r="4.5" fill={s.color} stroke="var(--surface)" strokeWidth="2" />}</g> })}
      </svg>
      <div className="side-r" style={{ height: h }}><span style={{ top: -6 }}>{l.fmt ? l.fmt(max) : short(max)}</span>{ends.map((e) => <span key={e.s.key} style={{ top: e.y - 7, color: 'var(--text)' }}>{e.s.end}</span>)}</div>
    </div>
  )
}

export function slots(from: string, to: string, step: number) { const s = step * 1000, a = Math.floor(new Date(from).getTime() / s) * s, b = new Date(to).getTime(), r: number[] = []; for (let x = a; x < b && r.length < 600; x += s) r.push(x); return r }

/** Log hacmi: hata ve uyarılar üstte kendi ölçeğinde, geri kalanı altta. Az sayıdaki hata çok sayıdaki olağan satırın altında kaybolmaz. */
export function LogHistogram({ h, onRange, marks }: { h: Histogram; onRange?: Props['onRange']; marks?: Mark[] }): ReactNode {
  const times = slots(h.from, h.to, h.step), at = new Map(times.map((x, i) => [x, i]))
  const v = { error: times.map(() => 0), warn: times.map(() => 0), other: times.map(() => 0) }, sum = { error: 0, warn: 0, other: 0 }
  for (const r of h.rows) { const i = at.get(new Date(r.t).getTime()), k = r.level === 'error' || r.level === 'fatal' ? 'error' : r.level === 'warn' ? 'warn' : 'other'; sum[k] += Number(r.n); if (i !== undefined) v[k][i] += Number(r.n) }
  const top = sum.error + sum.warn > 0, both = top && sum.other > 0
  const lanes: Lane[] = []
  if (top) lanes.push({ key: 'bad', kind: 'bars', height: both ? 64 : 96, series: [{ key: 'e', name: t('errors'), color: 'var(--error-fill)', values: v.error }, { key: 'w', name: t('warnings'), color: 'var(--warn-fill)', values: v.warn }] })
  if (sum.other || !top) lanes.push({ key: 'rest', kind: 'bars', height: both ? 28 : 96, series: [{ key: 'o', name: t('other'), color: 'var(--quiet)', values: v.other }] })
  const part = (dot: string, name: string, n: number) => <span><i className={`dot ${dot}`} />{name} <b><Count v={n} f={num} /></b></span>
  return <Lanes times={times} step={h.step} onRange={onRange} marks={marks} lanes={lanes} legend={<><span className="grow"><b><Count v={sum.error + sum.warn + sum.other} f={num} /></b> {t('lines')}</span>{part('error', t('errors'), sum.error)}{part('warn', t('warnings'), sum.warn)}{part('', t('other'), sum.other)}</>} />
}

/** Bir kalıbın önceki ve şimdiki penceredeki dağılımı. Önceki pencere ve değişmeyen kalıplar gridir. */
export function Trend({ p, hot, level }: { p: Pattern; hot: boolean; level?: Level }) {
  const v = p.trend ?? [], split = p.split ?? 0, max = Math.max(8, ...v)
  return <div className="trend" role="img" aria-label={`${t('overTime')}. ${t('before')}: ${num(p.before)}, ${t('count')}: ${num(p.count)}`}>{v.map((n, i) => <i key={i} title={num(n)}>{n > 0 && <b className={hot && i >= split ? (level ?? p.level) : ''} style={{ height: `${(100 * n) / max}%` }} />}</i>)}</div>
}
export const spanLabel = (from: string, to: string) => `${when(from)} – ${day(from) === day(to) ? clock(to, false).slice(0, 5) : when(to)}`
