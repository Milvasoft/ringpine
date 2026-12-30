import { useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { ago, t, clock, date, day, num, when } from '../i18n'
import { copy, go, qs, quote, useApi, useLocation, useMedia, useStored, type Log } from '../lib'
import { useArrivals } from '../motion'
import { Bar, Drawer, Err, Icon, Link, Lv, Menu, ProjectTag, Tabs, useToast } from '../ui'
import { cell, LogHead } from './LogView'
import { HostLine } from './HostLine'
import { ShareButton } from './Share'
import { DiagnoseButton } from './Diagnose'
import { StackView } from './StackView'
import { device, deviceText, HIDDEN, Steps } from './Steps'

export const codeOf = (x: { source_file: string; source_line: number; source_function: string }) => [x.source_file && x.source_file + (x.source_line ? `:${x.source_line}` : ''), x.source_function].filter(Boolean).join('  ')

type Json = string | number | boolean | null | Json[] | { [k: string]: Json }
/** Öznitelikler metin olarak saklanır; sayı, doğru/yanlış ve iç içe JSON burada geri çevrilir. "007" ve 15 haneden uzun numaralar metin kalır. */
const typed = (v: string): Json => {
  if (v === 'true' || v === 'false' || v === 'null' || (/^-?(0|[1-9]\d{0,14})(\.\d{1,12})?$/.test(v) && v.length < 17) || /^[[{]/.test(v)) try { return JSON.parse(v) as Json } catch { /* metin */ }
  return v
}
const TOKEN = /("(?:[^"\\]|\\.)*")(\s*:)?|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?|\b(?:true|false|null)\b/g
function Colored({ json }: { json: string }) {
  const out: ReactNode[] = []
  let at = 0
  for (const m of json.matchAll(TOKEN)) {
    if (m.index > at) out.push(json.slice(at, m.index))
    out.push(<span key={m.index} className={m[2] ? 'jk' : 'jv'}>{m[1] ?? m[0]}</span>); if (m[2]) out.push(m[2])
    at = m.index + m[0].length
  }
  return <>{out}{json.slice(at)}</>
}
const record = (l: Log): Json => ({
  id: l.id, timestamp: l.ts, level: l.level, service: l.service,
  ...Object.fromEntries((['env', 'host', 'version', 'commit', 'trace_id', 'span_id'] as const).filter((k) => l[k]).map((k) => [k, l[k]])),
  message: l.message, ...(l.template && l.template !== l.message ? { template: l.template } : {}), ...(l.duration_ms !== null ? { duration_ms: l.duration_ms } : {}),
  ...(l.exception_type ? { exception_type: l.exception_type } : {}), ...(l.source_file ? { source: codeOf(l) } : {}), ...(l.exception ? { exception: l.exception } : {}),
  properties: Object.fromEntries(Object.entries(l.attrs).map(([k, v]) => [k, typed(v)])),
})

interface Props { log: Log; onFilter?: (f: string) => void; /** Kart Loglar sayfasındaysa: satırın kendisi listeden çıkarılabilir. */ hides?: boolean; onPick?: (l: Log) => void }
/** Geniş ekranda listenin yanında duran kart. Liste açık kalır; başka satıra tıklayınca kart ona geçer. */
function LogCard({ onClose, ...p }: Props & { onClose: () => void }) {
  const [out, setOut] = useState(false)
  return <aside className={'card logcard' + (out ? ' out' : '')} aria-label={t('details')} onAnimationEnd={(e) => { if (out && e.target === e.currentTarget) onClose() }}><Body {...p} close={<button className="btn ghost icon" data-tour="log-close" aria-label={t('close')} onClick={() => setOut(true)}><Icon n="close" /></button>} /></aside>
}

/** Loga tıklanan her sayfanın ortak düzeni: içerik solda, seçilen kayıt sağdaki kartta. Kart sığmıyorsa çekmecede açılır. */
export function WithLog({ log, onPick, onFilter, className = '', min = 1180, children }: { log: Log | null; onPick: (l: Log | null) => void; onFilter?: (f: string) => void; className?: string; min?: number; children: ReactNode }) {
  const wide = useMedia(`(min-width: ${min}px)`), { params } = useLocation(), box = useRef<HTMLDivElement>(null), [width, setWidth] = useStored('log-card-width', 0)
  // Loglar dışındaki sayfalarda süzgeç, Loglar sayfasını o süzgeçle açar
  const search = (f: string) => { const age = Date.now() - Date.parse(log!.ts); go('/logs' + qs({ q: f, from: params.get('from') ?? (age < 864e5 ? '24h' : age < 6048e5 ? '7d' : '30d'), to: params.get('to') })) }
  const p = log && { log, onPick, onFilter: onFilter ?? search, hides: !!onFilter, onClose: () => { const b = box.current; if (b?.querySelector('.cardside')?.contains(document.activeElement)) b.querySelector<HTMLElement>('.log.on, .line.on, tr.on')?.focus(); onPick(null) } }
  return <div ref={box} className={`split ${className}${log && wide ? ' picked' : ''}`} style={width ? { '--card': `${width}px` } as CSSProperties : undefined} onKeyDown={(e) => { if (e.key === 'Escape' && wide && !(e.target as HTMLElement).closest('[role=dialog]')) box.current?.querySelector<HTMLElement>('.cardside [data-tour="log-close"]')?.click() }}>
    {children}
    {p && (wide ? <div className="cardside"><Grip box={box} width={width} onChange={setWidth} /><LogCard {...p} /></div> : <Drawer onClose={p.onClose} title={t('details')}><Body {...p} /></Drawer>)}
  </div>
}
/** Kart ile liste arasındaki tutamaç. Sürüklerken genişlik doğrudan stile yazılır, bırakınca saklanır. */
function Grip({ box, width, onChange }: { box: React.RefObject<HTMLDivElement | null>; width: number; onChange: (w: number) => void }) {
  const [on, setOn] = useState(false), last = useRef(0)
  const now = (e: React.SyntheticEvent) => Math.round(e.currentTarget.parentElement!.getBoundingClientRect().width)
  const set = (w: number) => { last.current = Math.round(Math.max(360, w)); box.current?.style.setProperty('--card', `${last.current}px`) }
  const reset = () => { box.current?.style.removeProperty('--card'); onChange(0) }
  const end = (e: React.PointerEvent) => { if (!on) return; setOn(false); if (last.current) onChange(now(e)) }
  return <div className={'grip' + (on ? ' on' : '')} data-tour="log-resize" role="separator" aria-orientation="vertical" aria-label={t('resizeCard')} aria-valuemin={360} aria-valuenow={width || undefined} title={t('resizeCard')} tabIndex={0}
    onPointerDown={(e) => { if (e.button) return; e.preventDefault(); last.current = 0; e.currentTarget.setPointerCapture(e.pointerId); setOn(true) }}
    onPointerMove={(e) => { if (on) set(e.currentTarget.parentElement!.getBoundingClientRect().right - e.clientX - 8) }} onPointerUp={end} onPointerCancel={end} onDoubleClick={reset}
    onKeyDown={(e) => { const d = e.key === 'ArrowLeft' ? 24 : e.key === 'ArrowRight' ? -24 : 0; if (d) { e.preventDefault(); set(now(e) + d); onChange(now(e)) } else if (e.key === 'Home') reset() }}><i /></div>
}

/** Log satırları. Ok tuşlarıyla gezilir; kart açıksa kart da izler. Seçilen satırla aynı isteğin satırları solda çizgiyle birleşir. */
export function LogRows({ rows, live = false, sel, onPick, cols = [], view = '' }: { rows: Log[]; /** Satırlar üstten eklenir */ live?: boolean; sel: Log | null; onPick: (l: Log) => void; cols?: string[]; view?: string }) {
  const joined = !!sel?.trace_id && rows.filter((r) => r.trace_id === sel.trace_id).length > 1
  const dated = rows.length > 0 && (day(rows[0].ts) !== day(rows[rows.length - 1].ts) || day(rows[0].ts) !== day(new Date().toISOString()))
  const ref = useArrivals(live, live ? rows.slice(0, 200).map((r) => r.id) : [])
  const step = (e: React.KeyboardEvent) => {
    if (e.ctrlKey || e.metaKey || e.altKey) return
    if (e.key === 'Home' || e.key === 'End') { const l = e.currentTarget.querySelectorAll<HTMLElement>('button.log'), i = e.key === 'Home' ? 0 : l.length - 1; e.preventDefault(); l[i]?.focus(); if (sel && rows[i]) onPick(rows[i]); return }
    const d = e.key === 'ArrowDown' || e.key === 'j' ? 1 : e.key === 'ArrowUp' || e.key === 'k' ? -1 : 0, el = (e.target as HTMLElement).closest('.log'), to = d > 0 ? el?.nextElementSibling : el?.previousElementSibling
    if (!d || !to?.matches('button.log')) return
    e.preventDefault(); (to as HTMLElement).focus()
    const i = rows.findIndex((r) => r.id === sel?.id); if (sel && rows[i + d]) onPick(rows[i + d])
  }
  return <div ref={ref} onKeyDown={step} className={(view ? `rows-${view}` : '') + (cols.length ? ' withcols' : '')} style={cols.length ? { '--cols': cols.length } as CSSProperties : undefined}>{rows.length > 0 && <LogHead cols={cols} dated={dated} />}{rows.map((r, i) => {
    const same = joined && r.trace_id === sel?.trace_id, near = (x?: Log) => same && x?.trace_id === r.trace_id, at = clock(r.ts)
    return <button key={r.id} className={`log ${r.level}${dated ? ' dated' : ''}${sel?.id === r.id ? ' on' : ''}${same ? ' same' : ''}${same && !near(rows[i - 1]) ? ' first' : ''}${same && !near(rows[i + 1]) ? ' last' : ''}`} aria-expanded={sel?.id === r.id} onClick={() => onPick(r)} title={when(r.ts)}>
      <time>{dated && <em>{day(r.ts)} </em>}{at.slice(0, 8)}<em>{at.slice(8)}</em></time><Lv l={r.level} /><span className="svc cut soft">{r.service}</span>{cols.length > 0 && <span className="lcols">{cols.map((k) => { const v = cell(r, k); return <span key={k} className={'cut' + (v ? '' : ' faint')} title={v}>{v || '–'}</span> })}</span>}<span className="msg">{r.message}{r.exception_type && !r.message.includes(r.exception_type) && <em> {r.exception_type.split('.').pop()}</em>}</span>
    </button>
  })}</div>
}

function Body({ log, onFilter, hides, onPick, close }: Props & { close?: ReactNode }) {
  const [tab, setTab] = useState('details'), tabs = useRef<HTMLDivElement>(null)
  // Tıklanan satır ekrandan kalkar; odak kartta kalsın diye sekmeye geçer
  const open = onPick && ((l: Log) => { onPick(l); setTab('details'); tabs.current?.querySelector<HTMLElement>('[data-tour="log-tab-details"]')?.focus() })
  return <>
    <div className="row logtabs"><div className="grow" ref={tabs}><Tabs value={tab} onChange={setTab} items={[{ id: 'details', label: t('detail'), tour: 'log-tab-details' }, { id: 'json', label: 'JSON', tour: 'log-tab-json' }, { id: 'trace', label: 'Trace', tour: 'log-tab-trace' }, { id: 'context', label: t('context'), tour: 'log-tab-context' }]} /></div>{close}</div>
    <div className="logbody" key={log.id + tab}>
      {tab === 'details' ? <Details log={log} onFilter={onFilter} hides={hides} /> : tab === 'json' ? <JsonBox value={record(log)} tour="log-copy-json" /> : tab === 'trace' ? <Chain log={log} onPick={onPick} /> : <Context log={log} onPick={open} />}
    </div>
  </>
}
/** Hariç tutulan kalıpların metni: süzgeçte yalnızca numara durur. */
export const nameOf = new Map<string, string>()
function Actions({ k, name, v, onFilter }: { k: string; name: string; v: string; onFilter?: (f: string) => void }) {
  const toast = useToast()
  return <span className="row nowrap acts">
    {onFilter && <><button className="btn ghost small icon" aria-label={`${t('onlyThis')}: ${name}`} title={t('onlyThis')} onClick={() => onFilter(`${k} = ${quote(v)}`)}><Icon n="plus" s={13} /></button><button className="btn ghost small icon not" aria-label={`${t('notThis')}: ${name}`} title={t('notThis')} onClick={() => onFilter(`${k} != ${quote(v)}`)}><Icon n="exclude" s={13} /><span>{t('notThis')}</span></button></>}
    <button className="btn ghost small icon" aria-label={`${t('copy')}: ${name}`} title={t('copy')} onClick={() => copy(v).then(() => toast(t('copied')))}><Icon n="copy" s={13} /></button>
  </span>
}
function Details({ log, onFilter, hides }: Props) {
  const main: [string, string, string][] = ([['service', t('service'), log.service], ['env', t('env'), log.env], ['host', t('host'), log.host], ['version', t('version'), log.version], ['commit', t('commit'), log.commit], ['trace_id', 'TraceId', log.trace_id], ['span_id', 'SpanId', log.span_id], ['exception_type', t('exceptionType'), log.exception_type]] as [string, string, string][]).filter((x) => x[2])
  const attrs = Object.entries(log.attrs).filter(([k]) => !HIDDEN.has(k))
  return <>
    <div className="stack" style={{ gap: 9 }}><div className="row wrap cardtop"><span lang="en" className={`badge ${log.level}`}>{log.level}</span><span className="faint">{ago(log.ts)}</span><ProjectTag id={log.project} /><span className="row nowrap">{hides && onFilter && <Menu className="btn small" label={t('notThis')} icon="exclude" tour="log-exclude" items={[{ label: t('notLikeThis'), note: log.template || log.message, tour: 'log-exclude-pattern', run: () => { nameOf.set(log.pattern_id, log.template || log.message); onFilter(`pattern != ${log.pattern_id}`) } }, log.service ? { label: t('service'), note: log.service, tour: 'log-exclude-service', run: () => onFilter(`service != ${quote(log.service)}`) } : null, { label: t('level'), note: log.level, tour: 'log-exclude-level', run: () => onFilter(`level != ${log.level}`) }].filter((x) => x !== null)} />}{/^(warn|error|fatal)$/.test(log.level) && <DiagnoseButton small primary={false} tour="log-diagnose" subject={{ log: log.id }} />}<ShareButton small tour="log-share" body={{ kind: 'log', id: log.id }} /></span></div><h2 className="logtitle">{log.message}</h2></div>
    {log.host && <HostLine hosts={[log.host]} project={log.project} at={log.ts} />}
    <dl className="props">
      <div><dt>{t('time')}</dt><dd className="mono">{date(log.ts)} {clock(log.ts)}</dd><Actions k="time" name={t('time')} v={log.ts} /></div>
      <div><dt>{t('level')}</dt><dd><Lv l={log.level} /></dd><Actions k="level" name={t('level')} v={log.level} onFilter={onFilter} /></div>
      {main.map(([k, name, v]) => <div key={k}><dt>{name}</dt><dd className={k.endsWith('_id') || k === 'commit' ? 'mono' : ''}>{v}</dd><Actions k={k} name={name} v={v} onFilter={k === 'span_id' ? undefined : onFilter} /></div>)}
      {device(log.attrs).map(([k, name, v]) => <div key={k}><dt>{name}</dt><dd className="any">{deviceText(k, log.attrs)}</dd><Actions k={k} name={name} v={v} onFilter={onFilter} /></div>)}
      {log.duration_ms !== null && <div><dt>{t('duration')}</dt><dd>{num(log.duration_ms)} ms</dd></div>}
      <div><dt>{t('openPattern')}</dt><dd><Link className="link" to={`/patterns/${log.pattern_id}`} data-tour="log-pattern">{t('similar')}</Link></dd></div>
    </dl>
    {log.exception ? <section className="stack" style={{ gap: 8 }}><h2>{t('stack')}</h2><StackView key={log.id} log={log}><Stack log={log} /></StackView></section> : codeOf(log) && <section className="stack" style={{ gap: 8 }}><h2>{t('code')}</h2><p className="mono soft any">{codeOf(log)}</p></section>}
    <Steps log={log} />
    {attrs.length > 0 && <section className="stack" style={{ gap: 8 }}><h2>{t('properties')}</h2>
      <div className="codewrap"><div className="codebox json"><pre>{'{'}</pre>{attrs.map(([k, v], i) => <div key={k} className="jrow"><pre><Colored json={`${JSON.stringify(k)}: ${JSON.stringify(typed(v), null, 2)}${i < attrs.length - 1 ? ',' : ''}`} /></pre><Actions k={k} name={k} v={v} onFilter={onFilter} /></div>)}<pre>{'}'}</pre></div>
        <CopyAll text={JSON.stringify(Object.fromEntries(attrs.map(([k, v]) => [k, typed(v)])), null, 2)} tour="log-copy-properties" /></div>
    </section>}
  </>
}
const LIBRARY = /^(at )?(System\.|Microsoft\.|java\.|javax\.|jdk\.|sun\.|org\.springframework|org\.apache|node:)|node_modules|node:internal|site-packages|--- End of/
/** Stack trace, satır satır: hatanın çıktığı satır işaretli, kütüphane satırları soluk. Metnin kendisi değişmez. */
function Stack({ log }: { log: Log }) {
  const lines = log.exception.replace(/\r/g, '').trimEnd().split('\n')
  const file = log.source_file.split(/[\\/]/).pop() ?? '', here = file && log.source_line ? new RegExp(`${file.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\W+(?:line )?${log.source_line}\\b`) : null
  const hit = here ? lines.findIndex((l) => here.test(l)) : -1
  return <div className="codewrap"><div className="codebox" tabIndex={0}><pre>{lines.map((l, i) => {
    const s = l.trim(), frame = i > 0 && /^(at |File "|from |#\d+ |\.\.\. |--- End)|^\s|:\d+(:in|\)?$)/.test(l)
    return <div key={i} className={i === hit ? 'frame hit' : frame ? (LIBRARY.test(s) ? 'frame' : 'frame own') : ''}>{s || ' '}</div>
  })}</pre></div><CopyAll text={log.exception} tour="log-copy-stack" /></div>
}
function CopyAll({ text, tour }: { text: string; tour: string }) {
  const toast = useToast()
  return <button className="btn small icon" data-tour={tour} aria-label={t('copy')} title={t('copy')} onClick={() => copy(text).then(() => toast(t('copied')))}><Icon n="copy" s={14} /></button>
}
function JsonBox({ value, tour }: { value: Json; tour: string }) {
  const s = JSON.stringify(value, null, 2)
  return <div className="codewrap"><div className="codebox json full" tabIndex={0}><pre><Colored json={s} /></pre></div><CopyAll text={s} tour={tour} /></div>
}
/** Aynı isteğin bütün servislerdeki satırları, istek başından geçen süreyle. */
function Chain({ log, onPick }: Props) {
  const r = useApi<Log[]>(log.trace_id ? `/traces/${encodeURIComponent(log.trace_id)}` : null)
  if (!log.trace_id) return <p className="soft">{t('noTraceId')}</p>
  if (r.error) return <Err e={r.error} retry={r.reload} />
  const rows = r.data ?? [], t0 = rows.length ? new Date(rows[0].ts).getTime() : 0, total = Math.max(1, rows.length ? new Date(rows[rows.length - 1].ts).getTime() - t0 : 1)
  return <>
    <Bar on={r.loading} />
    {rows.length > 0 && <><div className="row"><span className="soft grow">{num(rows.length)} {t('lines')} · {num(new Set(rows.map((x) => x.service)).size)} {t('servicesCount')} · {num(total)} ms</span><Link className="btn small" to={`/traces/${encodeURIComponent(log.trace_id)}`} data-tour="log-trace">{t('openTrace')}</Link></div>
      <Lines rows={rows} on={log.id} onPick={onPick} left={(x) => `+${num(new Date(x.ts).getTime() - t0)} ms`} bar={(x) => (new Date(x.ts).getTime() - t0) / total} /></>}
  </>
}
function Context({ log, onPick }: Props) {
  const r = useApi<Log[]>(`/logs/${log.id}/context`)
  if (r.error) return <Err e={r.error} retry={r.reload} />
  return <><Bar on={r.loading} />{r.data && <Lines rows={r.data} on={log.id} onPick={onPick} left={(x) => clock(x.ts)} />}</>
}
function Lines({ rows, on, onPick, left, bar }: { rows: Log[]; on: string; onPick?: (l: Log) => void; left: (l: Log) => string; bar?: (l: Log) => number }) {
  return <div className="lines">{rows.map((x) => <button key={x.id} className={`line ${x.level}${x.id === on ? ' on' : ''}`} disabled={!onPick || x.id === on} aria-current={x.id === on || undefined} onClick={() => onPick?.(x)}>
    <span className="row"><time>{left(x)}</time><span className="svc grow cut">{x.service}</span><Lv l={x.level} /></span><span className="msg">{x.message}</span>
    {bar && <span className="rail"><i style={{ left: `calc((100% - 8px) * ${bar(x)})` }} /></span>}
  </button>)}</div>
}
