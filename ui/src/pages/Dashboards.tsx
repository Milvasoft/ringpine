import { useEffect, useMemo, useRef, useState } from 'react'
import { Lanes, slots, type Series } from '../chart'
import { ago, num, percent, t, tf, when, type Key } from '../i18n'
import { addFilter, api, go, qs, quote, setParams, useApi, useLocation, useRange, useScope, type ApiError, type Level } from '../lib'
import { send, useAct, useCan } from '../me'
import { Count } from '../motion'
import { RangePicker } from '../range'
import { Bar, Confirm, Drawer, Empty, Err, Field, Head, Icon, Link, Menu, Segments, Select, useToast } from '../ui'
import { Waiting } from '../Waiting'
import { unitOf, withUnit, type Metric } from '../units'
import { FullBar, TextBlock, useFull, withPlace } from './DashboardExtras'
import { ServiceFilter } from './Patterns'

export interface Measure { source: 'logs' | 'duration' | 'metric'; query: string; metric: string; agg: string; service: string; env: string; group: string }
type Kind = 'lines' | 'bars' | 'number' | 'top' | 'text'
export interface Widget { id: string; title: string; kind: Kind; measure: Measure; w: number; h: number; limit: number; unit: string; text: string }
export interface Board { id: string; name: string; description: string; widgets: Widget[]; by: string; updated: string }
interface Data { value?: number | null; before?: number | null; rows?: { name: string; value: number }[]; from: string; to: string; step: number; series?: { name: string | null; other: boolean; points: [string, number][] }[] }

const EMPTY: Measure = { source: 'logs', query: '', metric: '', agg: '', service: '', env: '', group: '' }
export const make = (x: Partial<Omit<Widget, 'measure'>> & { measure?: Partial<Measure> }): Widget => ({ id: Math.random().toString(36).slice(2, 12), title: '', kind: 'lines', w: 6, h: 2, limit: 7, unit: '', text: '', ...x, measure: { ...EMPTY, ...x.measure } })
/** Her kurulumda bir şey gösteren başlangıç panosu: yalnızca loglardan okunur. */
const overview = () => [
  make({ title: t('errors'), kind: 'number', w: 3, h: 1, measure: { query: 'level >= error' } }), make({ title: t('warnings'), kind: 'number', w: 3, h: 1, measure: { query: 'level = warn' } }), make({ title: t('volume'), kind: 'number', w: 3, h: 1 }), make({ title: `${t('duration')} p95`, kind: 'number', w: 3, h: 1, measure: { source: 'duration', agg: 'p95' } }),
  make({ title: t('errorsByService'), kind: 'bars', w: 12, measure: { query: 'level >= error', group: 'service' } }),
  make({ title: t('topErrorTypes'), kind: 'top', measure: { query: 'level >= error', group: 'exception_type' }, limit: 8 }), make({ title: t('durationByService'), kind: 'lines', measure: { source: 'duration', agg: 'p95', group: 'service' } }),
]

function useData(w: Widget, range: { from: string; to: string }, tick: number) {
  const project = useScope(), body = JSON.stringify({ kind: w.kind, measure: w.measure, limit: w.limit, ...range }), [s, set] = useState<{ data?: Data; error?: ApiError; loading: boolean }>({ loading: true })
  useEffect(() => {
    const c = new AbortController()
    set((x) => ({ data: x.data, loading: true }))
    const x = setTimeout(() => api<Data>('/dashboards/data', { method: 'POST', body: JSON.parse(body), signal: c.signal }).then((data) => set({ data, loading: false }), (error) => { if (error.name !== 'AbortError') set({ error, loading: false }) }), 120)
    return () => { clearTimeout(x); c.abort() }
  }, [body, project, tick])
  return s
}
const LEVEL: Record<string, string> = { fatal: 'var(--c7)', error: 'var(--error-fill)', warn: 'var(--warn-fill)', info: 'var(--c1)', debug: 'var(--other)', trace: 'var(--quiet)' }
const HEIGHT = [0, 84, 168, 300]

function Chart({ w, d, onRange }: { w: Widget; d: Data; onRange?: (a: number, b: number) => void }) {
  // Renk ada bağlıdır: yenilenince sıra değişse de çizginin rengi değişmez
  const slot = useRef(new Map<string, number>()), series = d.series ?? [], times = slots(d.from, d.to, d.step), at = new Map(times.map((x, i) => [x, i]))
  const color = (name: string) => { if (w.measure.group === 'level' && LEVEL[name as Level]) return LEVEL[name as Level]; const m = slot.current; if (!m.has(name)) m.set(name, m.size); return m.get(name)! < 7 ? `var(--c${m.get(name)! + 1})` : 'var(--other)' }
  const list: Series[] = series.map((s, i) => { const values = times.map(() => (w.measure.source === 'logs' ? 0 : NaN)); for (const [x, v] of s.points) { const j = at.get(Date.parse(x)); if (j !== undefined) values[j] = v } return { key: String(i), name: s.other ? t('otherRest') : s.name === null ? w.title || t('count') : s.name || t('empty'), color: s.other ? 'var(--quiet)' : s.name === null ? 'var(--accent)' : color(s.name), values } })
  if (!list.length || list.every((s) => s.values.every((v) => !Number.isFinite(v) || v === 0))) return <p className="faint nodata" style={{ minHeight: HEIGHT[w.h] }}>{t('noData')}</p>
  return <Lanes times={times} step={d.step} onRange={onRange} lanes={[{ key: 'a', kind: w.kind === 'bars' ? 'bars' : 'lines', series: list, height: HEIGHT[w.h], fmt: (v) => withUnit(v, w.measure, w.unit) }]} legend={list.length > 1 ? list.map((s) => <span key={s.key} className="row" style={{ gap: 0 }}><i className="dot" style={{ background: s.color }} /><span className="cut" style={{ maxWidth: 220 }}>{s.name}</span></span>) : undefined} />
}
export function Content({ w, range, tick, onRange }: { w: Widget; range: { from: string; to: string }; tick: number; onRange?: (a: number, b: number) => void }) {
  const r = useData(w, range, tick), d = r.data, show = (v: number) => withUnit(v, w.measure, w.unit)
  const link = (name: string) => '/logs' + qs({ q: addFilter([w.measure.query, w.measure.service && `service = ${quote(w.measure.service)}`, w.measure.env && `env = ${quote(w.measure.env)}`].filter(Boolean).reduce((a, x) => (a ? addFilter(a, x) : x), ''), `${w.measure.group} = ${quote(name)}`), ...range })
  const change = d?.value && d.before ? (d.value - d.before) / d.before : null
  return <><Bar on={r.loading} />{r.error ? <Err e={r.error} /> : !d ? <div style={{ minHeight: HEIGHT[w.kind === 'number' ? 1 : w.h] }} />
    : w.kind === 'number' ? <div className="bignum"><b>{d.value === null || d.value === undefined ? '–' : <Count v={d.value} f={show} />}</b><span className="faint">{d.before === null || d.before === undefined ? t('noBefore') : tf('previously', { v: show(d.before) })}{change !== null && Math.abs(change) < 10 && ` (${change > 0 ? '+' : ''}${percent(change)})`}</span></div>
      : w.kind === 'top' ? (d.rows?.length ? <ol className="toplist" style={{ maxHeight: HEIGHT[w.h] + 60 }}>{d.rows.map((x) => { const max = Math.max(...d.rows!.map((y) => y.value)); return <li key={x.name} style={{ '--p': max ? x.value / max : 0 } as React.CSSProperties}>{w.measure.source === 'metric' || w.measure.group === 'template' ? <span className="grow cut" title={x.name}>{x.name}</span> : <Link to={link(x.name)}><span className="cut" title={x.name}>{x.name}</span></Link>}<span className="nowrap">{show(x.value)}</span></li> })}</ol> : <p className="faint nodata">{t('noData')}</p>)
        : <Chart w={w} d={d} onRange={onRange} />}</>
}

export function Dashboards() {
  const r = useApi<(Omit<Board, 'widgets'> & { widgets: number })[]>('/dashboards'), can = useCan(), [form, setForm] = useState(false)
  return (
    <div className="page">
      <Head title={t('dashboards')} tip={t('dashboardsTip')}>{can('dashboards.write') && <button className="btn primary" data-tour="dashboard-new" aria-haspopup="dialog" onClick={() => setForm(true)}><Icon n="plus" />{t('newDashboard')}</button>}</Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('name')}</th><th className="num">{t('charts')}</th><th>{t('changed')}</th></tr></thead><tbody>{r.data.map((d) => <tr key={d.id} className="open" onClick={() => go(`/dashboards/${d.id}`)}><td className="any"><Link to={`/dashboards/${d.id}`} className="link plain">{d.name}</Link>{d.description && <div className="faint">{d.description}</div>}</td><td className="num">{num(d.widgets)}</td><td className="soft nowrap" title={when(d.updated)}>{ago(d.updated)}<div className="faint">{d.by}</div></td></tr>)}</tbody></table></div> : <Empty title={t('noDashboards')} text={t('noDashboardsText')} />)}</div>
      {form && <Settings onClose={() => setForm(false)} />}
    </div>
  )
}
/** Panonun adı ve açıklaması. Yeni panoda ayrıca nereden başlanacağı. */
function Settings({ b, onSave, onDelete, onClose }: { b?: Board; onSave?: (name: string, description: string) => void; onDelete?: () => void; onClose: () => void }) {
  const [name, setName] = useState(b?.name ?? ''), [text, setText] = useState(b?.description ?? ''), [from, setFrom] = useState('overview'), [done, setDone] = useState(false), [del, setDel] = useState(false), act = useAct()
  const save = async (close: () => void) => {
    if (b) { setDone(true); onSave!(name.trim(), text.trim()); return close() }
    await act.run(async () => { const { id } = await send<{ id: string }>('POST', '/dashboards', { name, description: text, widgets: from === 'overview' ? overview() : [] }); setDone(true); close(); go(`/dashboards/${id}`); if (from === 'empty') sessionStorage.setItem(`dash-edit-${id}`, '1') })
  }
  const dirty = !done && (name !== (b?.name ?? '') || text !== (b?.description ?? ''))
  return (
    <Drawer title={t(b ? 'dashboardSettings' : 'newDashboard')} dirty={dirty} onClose={onClose} actions={onDelete && <button className="btn ghost icon" data-tour-act="never" data-tour="dashboard-delete" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="dashboard-save" disabled={act.busy || !name.trim()} onClick={() => save(close)}>{t(b ? 'apply' : 'create')}</button></>}>
      <div className="stack" data-tour-scope="dashboard-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="dashboard-name" autoComplete="off" maxLength={80} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
        <Field label={t('description')}>{(id) => <input id={id} className="input" data-tour="dashboard-description" autoComplete="off" maxLength={300} value={text} onChange={(e) => setText(e.target.value)} />}</Field>
        {!b && <div className="field"><div className="label">{t('startFrom')}</div><Segments label={t('startFrom')} tour="dashboard-start" value={from} onChange={setFrom} items={[{ id: 'overview', label: t('startOverview') }, { id: 'empty', label: t('startEmpty') }]} /></div>}</div>
      {del && <Confirm text={tf('deleteDashboard', { name: b!.name })} yes={t('remove')} onYes={onDelete!} onClose={() => setDel(false)} />}
    </Drawer>
  )
}

export function DashboardPage({ id }: { id: string }) {
  const r = useApi<Board>(`/dashboards/${id}`), can = useCan(), write = can('dashboards.write'), range = useRange('24h'), [tick, setTick] = useState(0), toast = useToast(), act = useAct()
  const { full, every, open: openFull } = useFull(), { params } = useLocation(), service = params.get('service') ?? '', env = params.get('env') ?? ''
  const store = `dash-draft-${id}`, [draft, setDraftState] = useState<Board | null>(() => { try { return JSON.parse(sessionStorage.getItem(store) ?? 'null') } catch { return null } })
  // Taslak sekmede saklanır: başka sayfaya bakıp dönünce yarım kalan düzenleme kaybolmaz
  const setDraft = (b: Board | null) => { setDraftState(b); if (b) sessionStorage.setItem(store, JSON.stringify(b)); else sessionStorage.removeItem(store) }
  const [edit, setEdit] = useState<Widget | 'new' | null>(null), [settings, setSettings] = useState(false), [ask, setAsk] = useState(false), drag = useRef<string | null>(null), [held, setHeld] = useState('')
  useEffect(() => { if (r.data && sessionStorage.getItem(`dash-edit-${id}`)) { sessionStorage.removeItem(`dash-edit-${id}`); setDraft(r.data) } }, [r.data]) // eslint-disable-line
  useEffect(() => { const x = setInterval(() => { if (!document.hidden && !range.to) setTick((v) => v + 1) }, full ? every : 60_000); return () => clearInterval(x) }, [range.to, full, every])
  const changed = !!draft && !!r.data && JSON.stringify([draft.name, draft.description, draft.widgets]) !== JSON.stringify([r.data.name, r.data.description, r.data.widgets])
  useEffect(() => { if (!changed) return; const f = (e: BeforeUnloadEvent) => e.preventDefault(); addEventListener('beforeunload', f); return () => removeEventListener('beforeunload', f) }, [changed])
  if (r.error?.status === 404) return <div className="page"><div className="card"><Empty title={t('notFound')} text={t('dashboardGone')}><Link className="btn" to="/dashboards">{t('dashboards')}</Link></Empty></div></div>
  const b = draft ?? r.data, list = b?.widgets ?? [], put = (widgets: Widget[]) => setDraft({ ...draft!, widgets })
  const move = (from: number, to: number) => { if (to < 0 || to >= list.length || from === to) return; const l = [...list]; l.splice(to, 0, ...l.splice(from, 1)); put(l) }
  const save = () => act.run(async () => { await send('PUT', `/dashboards/${id}`, { name: draft!.name, description: draft!.description, widgets: draft!.widgets, seen: draft!.updated }); setDraft(null); toast(t('saved')); r.reload() })
  const copy = () => act.run(async () => { const { id: made } = await send<{ id: string }>('POST', '/dashboards', { name: tf('apmCopyOf', { name: r.data!.name }).slice(0, 80), description: r.data!.description, widgets: r.data!.widgets }); toast(t('apmCopied')); go(`/dashboards/${made}`) })
  const onRange = (x: number, y: number) => setParams({ from: new Date(x).toISOString(), to: new Date(y).toISOString() })
  return (
    <div className="page">
      <Head title={b?.name ?? t('dashboards')} tip={b?.description || undefined} extra={draft && <span className="tag">{t('editing')}</span>}>
        {draft ? <><button className="btn" data-tour="dashboard-add" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" />{t('addChart')}</button><button className="btn icon" data-tour="dashboard-settings" aria-label={t('dashboardSettings')} title={t('dashboardSettings')} onClick={() => setSettings(true)}><Icon n="gear" /></button><button className="btn" onClick={() => (changed ? setAsk(true) : setDraft(null))}>{t('cancel')}</button><button className="btn primary" data-tour="dashboard-done" disabled={act.busy || !changed} onClick={save}>{t('save')}</button></>
          : full ? <FullBar /> : <><ServiceFilter /><RangePicker fallback="24h" tour="dashboard-range" /><button className="btn icon" aria-label={t('refresh')} title={t('refresh')} onClick={() => setTick(tick + 1)}><Icon n="refresh" /></button>{write && r.data && <button className="btn" data-tour="dashboard-edit" onClick={() => setDraft(r.data!)}><Icon n="edit" />{t('edit')}</button>}{r.data && <Menu className="btn icon" label={t('apmMore')} icon="dots" tour="dashboard-more" hide items={[{ label: t('apmFull'), note: t('apmFullNote'), icon: 'fit', tour: 'dashboard-full', run: openFull }, ...(write ? [{ label: t('apmDuplicate'), icon: 'copy', tour: 'dashboard-duplicate', run: () => { void copy() } }] : [])]} />}</>}</Head>
      {act.err && <Err e={act.err} retry={act.err.message === 'dashboard_changed' ? () => { act.setErr(undefined); setDraft(null); r.reload() } : undefined} />}{r.error && <Err e={r.error} retry={r.reload} />}<Bar on={r.loading} /><Waiting on={r.loading && !b} />
      {b && (list.length ? <div className={'board' + (draft ? ' editing' : '')}>{list.map((w, i) => (
        <section key={w.id} className={`card widget${held === w.id ? ' held' : ''}`} style={{ '--w': w.w } as React.CSSProperties} data-kind={w.kind} aria-label={w.title || t('chart')}
          draggable={!!draft && held === w.id} onDragStart={(e) => { drag.current = w.id; e.dataTransfer.effectAllowed = 'move' }} onDragEnd={() => { drag.current = null; setHeld('') }} onDragOver={(e) => { if (!drag.current) return; e.preventDefault(); const from = list.findIndex((x) => x.id === drag.current); if (from >= 0 && from !== i) move(from, i) }}>
          <header>{draft && <button className="btn ghost small icon grab" aria-label={t('dragToMove')} title={t('dragToMove')} onPointerDown={() => setHeld(w.id)} onPointerUp={() => setHeld('')} onKeyDown={(e) => { const d = e.key === 'ArrowLeft' || e.key === 'ArrowUp' ? -1 : e.key === 'ArrowRight' || e.key === 'ArrowDown' ? 1 : 0; if (d) { e.preventDefault(); move(i, i + d) } }}><Icon n="drag" s={14} /></button>}<h2 className="grow cut">{w.title}</h2>
            {draft && <><button className="btn ghost small icon" aria-label={`${t('edit')}: ${w.title}`} title={t('edit')} onClick={() => setEdit(w)}><Icon n="edit" s={14} /></button><button className="btn ghost small icon" aria-label={`${t('duplicate')}: ${w.title}`} title={t('duplicate')} onClick={() => put([...list.slice(0, i + 1), { ...w, id: make({}).id }, ...list.slice(i + 1)])}><Icon n="copy" s={14} /></button><button className="btn ghost small icon" aria-label={`${t('remove')}: ${w.title}`} title={t('remove')} onClick={() => put(list.filter((x) => x.id !== w.id))}><Icon n="trash" s={14} /></button></>}</header>
          <div className="body">{w.kind === 'text' ? <TextBlock text={w.text} /> : <Content w={withPlace(w, service, env)} range={range} tick={tick} onRange={draft ? undefined : onRange} />}</div>
        </section>))}</div> : <div className="card"><Empty title={t('emptyDashboard')} text={t('emptyDashboardText')}>{write && <button className="btn primary" onClick={() => { if (!draft) setDraft(r.data!); setEdit('new') }}>{t('addChart')}</button>}</Empty></div>)}
      {edit && draft && <Editor w={edit === 'new' ? null : edit} range={range} onClose={() => setEdit(null)} onDone={(w) => put(edit === 'new' ? [...list, w] : list.map((x) => (x.id === w.id ? w : x)))} />}
      {settings && draft && <Settings b={draft} onSave={(name, description) => setDraft({ ...draft, name, description })} onDelete={() => act.run(async () => { await send('DELETE', `/dashboards/${id}`); setDraft(null); go('/dashboards') })} onClose={() => setSettings(false)} />}
      {ask && <Confirm text={t('unsaved')} yes={t('discard')} no={t('keepEditing')} onYes={() => setDraft(null)} onClose={() => setAsk(false)} />}
    </div>
  )
}

export const AGGS: Record<Measure['source'], string[]> = { logs: [], duration: ['p50', 'p95', 'p99', 'avg', 'max'], metric: ['avg', 'max', 'min'] }
const COLUMNS = ['service', 'env', 'host', 'version', 'level', 'exception_type', 'template', 'source_file', 'project']
/** Kaynak, metrik ve hesap seçimi; pano parçası ile metrik uyarısı aynı alanları kullanır. */
export function MeasureFields({ m, set, tour, sources, metrics }: { m: Measure; set: (x: Partial<Measure>) => void; tour: string; sources: Measure['source'][]; metrics: Metric[] }) {
  const names = [...new Map(metrics.map((x) => [x.name, x])).values()].sort((a, b) => a.name.localeCompare(b.name)), kind = names.find((x) => x.name === m.metric)?.kind, fixed = m.source === 'metric' && !!kind && kind !== 'gauge'
  return <>
    <Field label={t('measureSource')}>{(id) => <Select id={id} label={t('measureSource')} tour={`${tour}-source`} width="100%" value={m.source} onChange={(v) => set({ source: v as Measure['source'], agg: v === 'duration' ? 'p95' : '', metric: '' })} options={sources.map((x) => ({ value: x, label: t(`source.${x}`) }))} />}</Field>
    {m.source === 'metric' && (names.length ? <Field label={t('metric')}>{(id) => <Select id={id} label={t('metric')} tour={`${tour}-metric`} width="100%" value={m.metric} onChange={(metric) => set({ metric, agg: '' })} options={names.map((x) => ({ value: x.name, label: x.name, note: x.unit }))} />}</Field> : <p className="note">{t('noMetrics')}</p>)}
    {m.source !== 'logs' && (fixed ? <p className="faint">{t(kind === 'counter' || kind === 'delta' ? 'counterNote' : 'histogramNote')}</p> : <Field label={t('calculation')}>{(id) => <Select id={id} label={t('calculation')} tour={`${tour}-agg`} width="100%" value={m.agg || (m.source === 'duration' ? 'p95' : 'avg')} onChange={(agg) => set({ agg })} options={AGGS[m.source].map((x) => ({ value: x, label: t(`agg.${x}` as Key) }))} />}</Field>)}
  </>
}
function Editor({ w, range, onClose, onDone }: { w: Widget | null; range: { from: string; to: string }; onClose: () => void; onDone: (w: Widget) => void }) {
  const first = useMemo(() => w ?? make({ kind: 'bars', measure: { query: 'level >= error' } }), [w]), [v, setV] = useState(first), [done, setDone] = useState(false)
  const metrics = useApi<Metric[]>('/metrics?from=7d'), services = useApi<{ service: string; env: string }[]>('/services?from=7d'), fields = useApi<{ k: string }[]>('/fields?from=24h')
  const set = (x: Partial<Widget>) => setV({ ...v, ...x }), m = v.measure, setM = (x: Partial<Measure>) => { const measure = { ...m, ...x }; set({ measure, unit: measure.source === 'metric' ? unitOf(metrics.data?.find((y) => y.name === measure.metric)) : '' }) }
  const [seen, setSeen] = useState(v), dirty = !done && JSON.stringify(v) !== JSON.stringify(first), ready = v.kind === 'text' ? !!v.text.trim() : !(m.source === 'metric' && !m.metric) && !(v.kind === 'top' && !m.group)
  // Önizleme yazma durunca yenilenir
  useEffect(() => { const x = setTimeout(() => setSeen(v), 450); return () => clearTimeout(x) }, [v])
  const pick = (l: string[], now: string, all: string) => [{ value: '', label: all }, ...[...new Set([...l, now])].filter(Boolean).sort().map((x) => ({ value: x, label: x }))]
  const groups = [...new Set([...COLUMNS, ...(fields.data ?? []).map((x) => x.k), m.group])].filter(Boolean)
  return (
    <Drawer title={t(w ? 'editChart' : 'addChart')} dirty={dirty} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="chart-save" disabled={!ready} onClick={() => { setDone(true); onDone({ ...v, title: v.title.trim() }); close() }}>{t(w ? 'apply' : 'add')}</button></>}>
      <div className="card body preview" aria-label={t('preview')}>{v.kind === 'text' ? <TextBlock text={v.text || t('apmTextEmpty')} /> : ready && seen.kind !== 'text' ? <Content w={{ ...seen, h: Math.min(seen.h, 2) }} range={range} tick={0} /> : <p className="faint nodata">{t(m.source === 'metric' && !m.metric ? 'pickMetric' : 'pickGroup')}</p>}</div>
      <div className="stack" data-tour-scope="chart-form" style={{ gap: 16 }}>
        <Field label={t('chartTitle')}>{(id) => <input id={id} className="input" data-autofocus data-tour="chart-title" autoComplete="off" maxLength={120} value={v.title} onChange={(e) => set({ title: e.target.value })} />}</Field>
        <div className="field"><div className="label">{t('chartKind')}</div><Segments label={t('chartKind')} tour="chart-kind" value={v.kind} onChange={(k) => set({ kind: k as Kind, ...(k === 'number' ? { w: Math.min(v.w, 4), h: 1 } : v.kind === 'number' || (v.kind === 'text' && v.h === 1) ? { w: 6, h: 2 } : {}) })} items={(['lines', 'bars', 'number', 'top', 'text'] as const).map((x) => ({ id: x, label: t(`chart.${x}`) }))} /></div>
        {v.kind === 'text' ? <Field label={t('apmText')} tip={t('apmTextTip')}>{(id) => <textarea id={id} className="input" data-tour="chart-text" rows={9} maxLength={4000} value={v.text} onChange={(e) => set({ text: e.target.value })} />}</Field> : <>
        <MeasureFields m={m} set={setM} tour="chart" sources={['logs', 'duration', 'metric']} metrics={metrics.data ?? []} />
        {m.source !== 'metric' && <Field label={t('ruleQuery')} tip={t('ruleQueryTip')}>{(id) => <input id={id} className="input mono" data-tour="chart-query" autoComplete="off" spellCheck={false} maxLength={2000} placeholder="level >= error" value={m.query} onChange={(e) => setM({ query: e.target.value })} />}</Field>}
        <div className="pair even"><Field label={t('service')}>{(id) => <Select id={id} label={t('service')} tour="chart-service" width="100%" value={m.service} onChange={(service) => setM({ service })} options={pick((services.data ?? []).map((x) => x.service), m.service, t('allServices'))} />}</Field><Field label={t('env')}>{(id) => <Select id={id} label={t('env')} tour="chart-env" width="100%" value={m.env} onChange={(env) => setM({ env })} options={pick((services.data ?? []).map((x) => x.env), m.env, t('allEnvs'))} />}</Field></div>
        {v.kind !== 'number' && <div className="pair"><Field label={t('groupBy')} tip={t('groupByTip')}>{(id) => <Select id={id} free label={t('groupBy')} tour="chart-group" width="100%" value={m.group} onChange={(group) => setM({ group })} options={[...(v.kind === 'top' ? [] : [{ value: '', label: t('noGroup') }]), ...groups.map((x) => ({ value: x, label: x }))]} />}</Field><Field label={t('atMost')}>{(id) => <Select id={id} label={t('atMost')} tour="chart-limit" width="100%" value={String(v.limit)} onChange={(x) => set({ limit: Number(x) })} options={[...new Set([3, 5, 7, ...(v.kind === 'top' ? [10, 20, 50] : []), v.limit])].sort((a, b) => a - b).map((x) => ({ value: String(x), label: String(x) }))} />}</Field></div>}</>}
        <div className="pair even"><div className="field"><div className="label">{t('width')}</div><Segments label={t('width')} tour="chart-width" value={String(v.w)} onChange={(x) => set({ w: Number(x) })} items={[{ id: '3', label: '¼' }, { id: '4', label: '⅓' }, { id: '6', label: '½' }, { id: '8', label: '⅔' }, { id: '12', label: t('full') }]} /></div>
          {v.kind !== 'number' && v.kind !== 'text' && <div className="field"><div className="label">{t('height')}</div><Segments label={t('height')} tour="chart-height" value={String(v.h)} onChange={(x) => set({ h: Number(x) })} items={[{ id: '1', label: t('small') }, { id: '2', label: t('medium') }, { id: '3', label: t('large') }]} /></div>}</div></div>
    </Drawer>
  )
}
