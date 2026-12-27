import { Fragment, useMemo, useState } from 'react'
import { num, t, tf, when } from '../i18n'
import { useApi, type Log } from '../lib'
import { Bar, Empty, Err, Head, Icon, Lv, ProjectTag } from '../ui'
import { Waiting } from '../Waiting'
import { LogRows, WithLog } from './LogDrawer'
import { dur } from '../units'
import { DiagnoseButton } from './Diagnose'

interface Span { ts: string; span_id: string; parent_id: string; name: string; kind: string; project: string; service: string; env: string; host: string; version: string; duration_ms: number; status: string; status_message: string; attrs: Record<string, string>; events: string }
/** Mikrosaniyeyi de koruyan zaman; Date yalnızca milisaniye tutar. */
const at = (ts: string) => Date.parse(ts.slice(0, 19) + 'Z') + Number('0' + (/\.\d+/.exec(ts)?.[0] ?? '')) * 1000
interface Node { s: Span; depth: number; from: number; kids: number; open: boolean }

function TraceRows({ rows, sel, onPick }: { rows: Log[]; sel: Log | null; onPick: (l: Log) => void }) {
  const t0 = new Date(rows[0].ts).getTime(), total = Math.max(1, new Date(rows[rows.length - 1].ts).getTime() - t0)
  return <div className="scroll"><table><thead><tr><th className="num">ms</th><th>{t('service')}</th><th>{t('level')}</th><th>{t('message')}</th></tr></thead><tbody>{rows.map((r) => { const d = new Date(r.ts).getTime() - t0; return <tr key={r.id} className={'open' + (sel?.id === r.id ? ' on' : '')} tabIndex={0} aria-selected={sel?.id === r.id} onClick={() => onPick(r)} onKeyDown={(e) => { if (e.key === 'Enter') onPick(r) }}><td className="num mono" style={{ width: 150 }}>+{num(d)}<span className={`rail ${r.level}`}><i style={{ left: `calc((100% - 8px) * ${d / total})` }} /></span></td><td className="nowrap">{r.service}</td><td><Lv l={r.level} /></td><td className="mono" style={{ overflowWrap: 'anywhere', minWidth: 260 }}>{r.message}</td></tr> })}</tbody></table></div>
}

/** Üst-alt ilişkisine göre sıralı satırlar. Üstü gelmemiş adım en üstte durur; kapatılanın altı gizlenir. */
function flatten(spans: Span[], closed: Set<string>): Node[] {
  const ids = new Set(spans.map((s) => s.span_id)), under = new Map<string, Span[]>(), roots: Span[] = [], out: Node[] = [], seen = new Set<string>()
  for (const s of spans) if (s.parent_id && ids.has(s.parent_id) && s.parent_id !== s.span_id) under.set(s.parent_id, [...(under.get(s.parent_id) ?? []), s]); else roots.push(s)
  const walk = (s: Span, depth: number) => { if (seen.has(s.span_id)) return; seen.add(s.span_id); const kids = under.get(s.span_id) ?? [], open = !closed.has(s.span_id); out.push({ s, depth, from: at(s.ts), kids: kids.length, open }); if (open) for (const k of kids) walk(k, depth + 1) }
  roots.forEach((s) => walk(s, 0))
  return out
}

/** Şelale: her adım, isteğin başından ne kadar sonra başladığını ve ne kadar sürdüğünü çubukla gösterir. */
function Waterfall({ spans, logs, sel, onPick }: { spans: Span[]; logs: Log[]; sel: Log | null; onPick: (l: Log) => void }) {
  const [closed, setClosed] = useState<Set<string>>(new Set()), [open, setOpen] = useState('')
  const rows = useMemo(() => flatten(spans, closed), [spans, closed])
  const t0 = Math.min(...spans.map((s) => at(s.ts))), total = Math.max(.001, ...spans.map((s) => at(s.ts) - t0 + s.duration_ms))
  // Renk servisi izler; yedi servisten sonrası gri kalır
  const color = useMemo(() => { const names = [...new Set(spans.map((s) => s.service))]; return (s: string) => { const i = names.indexOf(s); return i < 7 ? `var(--c${i + 1})` : 'var(--other)' } }, [spans])
  const flip = (id: string) => { const n = new Set(closed); if (!n.delete(id)) n.add(id); setClosed(n) }
  const step = (e: React.KeyboardEvent) => { const d = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0; if (!d) return; const l = [...e.currentTarget.querySelectorAll<HTMLElement>('.spanbtn')], i = l.indexOf(document.activeElement as HTMLElement); if (i >= 0 && l[i + d]) { e.preventDefault(); l[i + d].focus() } }
  return (
    <div className="fall" onKeyDown={step}>
      <div className="spanrow head2" aria-hidden="true"><span className="faint">{t('operation')}</span><span className="ticks">{[0, .25, .5, .75].map((x) => <i key={x} style={{ left: `${x * 100}%` }}>{dur(total * x)}</i>)}<i style={{ right: 0 }}>{dur(total)}</i></span></div>
      {rows.map(({ s, depth, from, kids, open: shown }) => {
        const on = open === s.span_id, left = (100 * (from - t0)) / total, width = (100 * s.duration_ms) / total, bad = s.status === 'error'
        return <Fragment key={s.span_id}><div className={'spanrow' + (on ? ' on' : '')}>
          <span className="spanname" style={{ paddingLeft: Math.min(depth, 12) * 14 }}>{kids ? <button className="twist" aria-expanded={shown} aria-label={`${t(shown ? 'collapse' : 'expand')}: ${s.name}`} onClick={() => flip(s.span_id)}><Icon n={shown ? 'down' : 'right'} s={13} /></button> : <span className="twist" />}
            <button className="spanbtn" aria-expanded={on} onClick={() => setOpen(on ? '' : s.span_id)}><i className="dot" style={{ background: color(s.service) }} /><span className="cut"><b className={bad ? 'err' : ''}>{s.name}</b> <span className="faint">{s.service}</span></span></button></span>
          <button className="track" tabIndex={-1} aria-hidden="true" onClick={() => setOpen(on ? '' : s.span_id)}><i style={{ left: `${left}%`, width: `max(2px, ${width}%)`, background: bad ? 'var(--error-fill)' : color(s.service) }} /><span className={left + width > 82 && left < 18 ? 'over' : undefined} style={left + width > 82 && left < 18 ? undefined : left + width > 82 ? { right: `calc(${100 - left}% + 6px)` } : { left: `calc(${left}% + max(2px, ${width}%) + 6px)` }}>{dur(s.duration_ms)}</span></button>
        </div>{on && <Detail s={s} after={from - t0} logs={logs.filter((l) => l.span_id === s.span_id)} sel={sel} onPick={onPick} />}</Fragment>
      })}
    </div>
  )
}
function Detail({ s, after, logs, sel, onPick }: { s: Span; after: number; logs: Log[]; sel: Log | null; onPick: (l: Log) => void }) {
  let events: { ts?: string; time?: string; name: string; attrs?: Record<string, string> }[] = []
  try { events = JSON.parse(s.events || '[]') } catch { /* bozuk kayıt */ }
  const main = ([[t('service'), s.service], [t('env'), s.env], [t('host'), s.host], [t('version'), s.version], [t('spanKind'), s.kind], [t('startsAfter'), dur(after)], [t('duration'), dur(s.duration_ms)], ['SpanId', s.span_id]] as const).filter((x) => x[1]), attrs = Object.entries(s.attrs)
  return (
    <div className="spandetail">
      {s.status_message && <p className="note bad any">{s.status_message}</p>}
      <div className="half"><dl className="props">{main.map(([k, v]) => <div key={k}><dt>{k}</dt><dd className="any">{v}</dd></div>)}</dl>
        {attrs.length > 0 && <dl className="props wideprops">{attrs.map(([k, v]) => <div key={k}><dt className="mono">{k}</dt><dd className="mono any">{v}</dd></div>)}</dl>}</div>
      {events.length > 0 && <section className="stack" style={{ gap: 6 }}><h3>{t('events')}</h3>{events.map((e, i) => <div key={i} className="codebox"><pre><b>{e.name}</b>{Object.entries(e.attrs ?? {}).map(([k, v]) => `\n${k}: ${v}`).join('')}</pre></div>)}</section>}
      {logs.length > 0 && <section className="stack" style={{ gap: 6 }}><h3>{t('logsOfStep')}</h3><div className="logs" style={{ margin: '0 -4px' }}><LogRows rows={logs} sel={sel} onPick={onPick} /></div></section>}
    </div>
  )
}

export function TracePage({ id }: { id: string }) {
  const path = `/traces/${encodeURIComponent(id)}`, r = useApi<Log[]>(path), sp = useApi<Span[]>(path + '/spans')
  const [sel, setSel] = useState<Log | null>(null), logs = r.data ?? [], spans = sp.data ?? [], first = spans[0]?.ts ?? logs[0]?.ts, both = !!r.data && !!sp.data
  const total = spans.length ? Math.max(...spans.map((s) => at(s.ts) + s.duration_ms)) - Math.min(...spans.map((s) => at(s.ts))) : 0
  return (
    <div className="page">
      <Head title={spans[0]?.name ?? t('trace')} extra={<><span className="soft mono any">{id}</span>{first && <span className="faint">{when(first)}</span>}{first && <ProjectTag id={spans[0]?.project ?? logs[0]?.project ?? ''} />}</>}>{first && <DiagnoseButton tour="trace-diagnose" subject={{ trace: id }} />}</Head>
      {(r.error ?? sp.error) && <Err e={(r.error ?? sp.error)!} retry={() => { r.reload(); sp.reload() }} />}<Bar on={r.loading || sp.loading} /><Waiting on={(r.loading || sp.loading) && !logs.length && !spans.length} />
      <WithLog log={sel} onPick={setSel}><div className="col">
        {spans.length > 0 && <div className="card"><header><h2 className="grow">{t('steps')}</h2><span className="soft">{tf('stepsSummary', { n: num(spans.length), s: num(new Set(spans.map((x) => x.service)).size), d: dur(total) })}</span></header>{spans.length >= 2000 && <p className="note" role="status" style={{ margin: '0 16px 8px' }}>{tf('stepsCut', { n: num(spans.length) })}</p>}<Waterfall spans={spans} logs={logs} sel={sel} onPick={setSel} /></div>}
        {logs.length > 0 && <div className="card">{spans.length > 0 && <header><h2>{t('logs')}</h2></header>}<TraceRows rows={logs} sel={sel} onPick={setSel} /></div>}
        {both && !logs.length && !spans.length && <div className="card"><Empty title={t('traceNone')} /></div>}
      </div></WithLog>
    </div>
  )
}
