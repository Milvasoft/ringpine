import { useMemo, useState } from 'react'
import { ago, low, num, t, tf, type Key } from '../i18n'
import { addFilter, api, go, qs, quote, setParams, useApi, useLocation, useRange } from '../lib'
import { send, useAct, useCan } from '../me'
import { RangePicker } from '../range'
import { Bar, Drawer, Empty, Err, Field, Head, Icon, InfoTip, Link, Select, useToast } from '../ui'
import { unitOf } from '../units'
import { AGGS, Content, make, type Board, type Measure, type Widget } from './Dashboards'
import { ServiceFilter } from './Patterns'

interface M { name: string; kind: string; unit: string; services: string[]; last_seen: string }
/** Açık bir grafik. Hepsi adreste durur: bağlantı aynı görünümü açar. */
interface Pick { n: string; a?: string; g?: string; f?: [string, string][] }
const read = (s: string | null): Pick[] => { try { const v = JSON.parse(s ?? '[]') as Pick[]; return Array.isArray(v) ? v.filter((x) => typeof x?.n === 'string' && (x.f === undefined || (Array.isArray(x.f) && x.f.every(Array.isArray)))).slice(0, 12) : [] } catch { return [] } }
// Log sütunu olan adlar metrikte alan olarak kullanılamaz
const RESERVED = ['level', 'version', 'commit', 'message', 'template', 'trace_id', 'span_id', 'exception', 'exception_type', 'pattern', 'file', 'duration', 'time', 'id'], usable = (k: string) => /^[\p{L}_][\p{L}\p{N}_.-]*$/u.test(k) && !RESERVED.includes(k)

export function Metrics() {
  const { params } = useLocation(), range = useRange('1h'), service = params.get('service') ?? '', env = params.get('env') ?? '', picks = useMemo(() => read(params.get('m')), [params.get('m')]) // eslint-disable-line
  const r = useApi<M[]>('/metrics/names' + qs({ from: /^(15m|1h|6h)$/.test(range.from) ? '24h' : range.from, to: range.to })), [q, setQ] = useState(''), [tick, setTick] = useState(0), [add, setAdd] = useState<Widget | null>(null)
  const put = (l: Pick[]) => setParams({ m: l.length ? JSON.stringify(l) : null }), on = new Set(picks.map((x) => x.n))
  const list = (r.data ?? []).filter((x) => (!service || x.services.includes(service)) && low(`${x.name} ${x.unit} ${x.services.join(' ')}`).includes(low(q.trim())))
  return (
    <div className="page">
      <Head title={t('metrics')} tip={t('apmMetricsTip')}><ServiceFilter /><RangePicker fallback="1h" tour="metrics-range" /><button className="btn icon" data-tour="metrics-refresh" aria-label={t('refresh')} title={t('refresh')} onClick={() => setTick(tick + 1)}><Icon n="refresh" /></button></Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      {r.data && !r.data.length ? <div className="card"><Empty title={t('apmNoMetrics')} text={t('noMetrics')}><Link className="btn" to="/connect">{t('connect')}</Link></Empty></div> : <div className="metricsplit">
        <aside className="card metriclist" aria-label={t('metrics')}><Bar on={r.loading} />
          <div className="findbox"><input className="input" type="search" data-tour="metrics-search" aria-label={t('apmFindMetric')} placeholder={t('apmFindMetric')} autoComplete="off" spellCheck={false} value={q} onChange={(e) => setQ(e.target.value)} /></div>
          <div className="metricrows">{list.slice(0, 400).map((x) => <button key={x.name} type="button" className="opt" aria-pressed={on.has(x.name)} title={ago(x.last_seen)} onClick={() => put(on.has(x.name) ? picks.filter((y) => y.n !== x.name) : [{ n: x.name }, ...picks].slice(0, 12))}><span className="grow any">{x.name}<small>{[t(`apmMetric.${x.kind}` as Key) ?? x.kind, x.unit, x.services.length > 1 ? `${num(x.services.length)} ${t('servicesCount')}` : x.services[0]].filter(Boolean).join(' · ')}</small></span>{on.has(x.name) && <Icon n="check" s={14} />}</button>)}{r.data && !list.length && <p className="faint savednone">{t('none')}</p>}{list.length > 400 && <p className="faint savednone">{tf('apmMoreMetrics', { n: num(list.length - 400) })}</p>}</div>
        </aside>
        <div className="stack grow" style={{ gap: 14 }}>{picks.length ? picks.map((p, i) => <Card key={p.n} p={p} m={r.data?.find((x) => x.name === p.n)} place={{ service, env }} range={range} tick={tick} onChange={(x) => put(picks.map((y, j) => (j === i ? x : y)))} onClose={() => put(picks.filter((_, j) => j !== i))} onAdd={setAdd} />) : <div className="card"><Empty title={t('pickMetric')} text={t('apmPickText')} /></div>}</div>
      </div>}
      {add && <AddTo w={add} onClose={() => setAdd(null)} />}
    </div>
  )
}

function Card({ p, m, place, range, tick, onChange, onClose, onAdd }: { p: Pick; m?: M; place: { service: string; env: string }; range: { from: string; to: string }; tick: number; onChange: (p: Pick) => void; onClose: () => void; onAdd: (w: Widget) => void }) {
  const labels = useApi<{ name: string; values: string[] }[]>('/metrics/labels' + qs({ name: p.n, ...range })), can = useCan(), [field, setField] = useState(''), f = p.f ?? []
  const names = (labels.data ?? []).filter((x) => usable(x.name)), wide = names.filter((x) => x.values.length > 1), gauge = !m || m.kind === 'gauge'
  const measure: Measure = { source: 'metric', metric: p.n, agg: p.a ?? '', group: p.g ?? '', ...place, query: f.reduce((s, [k, v]) => addFilter(s, `${k} = ${quote(v)}`), '') }
  const w = make({ title: p.n + (p.g ? ` · ${p.g}` : ''), kind: 'lines', measure, unit: unitOf(m && { ...m, service: '' }), limit: 7 })
  const zoom = (a: number, b: number) => setParams({ from: new Date(a).toISOString(), to: new Date(b).toISOString() })
  return (
    <section className="card widget" aria-label={p.n}>
      <header><h2 className="grow any" translate="no">{p.n}</h2>
        {can('dashboards.write') && <button className="btn small" data-tour="metric-add-dashboard" aria-haspopup="dialog" onClick={() => onAdd(w)}><Icon n="dashboards" s={14} />{t('apmToDashboard')}</button>}
        {can('alerts.write') && <Link className="btn small" data-tour="metric-create-alert" to={'/alerts' + qs({ measure: JSON.stringify({ ...measure, group: '' }) })}><Icon n="alerts" s={14} />{t('apmToAlert')}</Link>}
        <button className="btn ghost small icon" aria-label={`${t('close')}: ${p.n}`} onClick={onClose}><Icon n="close" s={14} /></button></header>
      <div className="body stack">
        <div className="row wrap">
          {gauge ? <Select label={t('calculation')} tour="metric-agg" value={p.a || 'avg'} onChange={(a) => onChange({ ...p, a: a === 'avg' ? undefined : a })} options={AGGS.metric.map((x) => ({ value: x, label: t(`agg.${x}` as Key) }))} /> : <span className="soft row" style={{ gap: 5 }}><InfoTip text={t(m.kind.startsWith('histogram') ? 'histogramNote' : 'counterNote')} />{t(m.kind.startsWith('histogram') ? 'apmMean' : 'apmPerMinute')}</span>}
          <Select label={t('groupBy')} tour="metric-group" value={p.g ?? ''} onChange={(g) => onChange({ ...p, g: g || undefined })} options={[{ value: '', label: t('noGroup') }, ...[...new Set([...wide.map((x) => x.name), ...(p.g ? [p.g] : [])])].map((x) => ({ value: x, label: tf('apmBy', { name: x }) }))]} />
          <Select label={t('apmFilterField')} tour="metric-filter-field" value={field} onChange={setField} options={[{ value: '', label: t('apmFilterField') }, ...names.map((x) => ({ value: x.name, label: x.name, note: num(x.values.length) }))]} />
          {field && <Select free label={t('apmFilterValue')} tour="metric-filter-value" value="" onChange={(v) => { onChange({ ...p, f: [...f.filter(([k]) => k !== field), [field, v]] }); setField('') }} options={(names.find((x) => x.name === field)?.values ?? []).map((x) => ({ value: x, label: x }))} />}
          {f.map(([k, v]) => <button key={k} className="btn" aria-label={`${t('clearFilter')}: ${k} = ${v}`} onClick={() => onChange({ ...p, f: f.filter(([x]) => x !== k) })}><span className="cut" style={{ maxWidth: 260 }}>{k} = {v}</span><Icon n="close" s={14} /></button>)}
        </div>
        <Content w={w} range={range} tick={tick} onRange={zoom} />
      </div>
    </section>
  )
}

/** Grafiği var olan ya da yeni bir panoya ekler. */
function AddTo({ w, onClose }: { w: Widget; onClose: () => void }) {
  const r = useApi<{ id: string; name: string }[]>('/dashboards'), [to, setTo] = useState<string | null>(null), [name, setName] = useState(''), [title, setTitle] = useState(w.title), act = useAct(), toast = useToast(), target = to ?? r.data?.[0]?.id ?? ''
  const save = (close: () => void) => act.run(async () => {
    const x = { ...w, title: title.trim() }
    if (target) { const b = await api<Board>(`/dashboards/${target}`); await send('PUT', `/dashboards/${target}`, { name: b.name, description: b.description, widgets: [...b.widgets, x], seen: b.updated }) } else { const { id } = await send<{ id: string }>('POST', '/dashboards', { name: name.trim(), description: '', widgets: [x] }); close(); return go(`/dashboards/${id}`) }
    toast(t('apmAdded')); close()
  })
  return (
    <Drawer title={t('apmToDashboard')} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="metric-add-save" disabled={act.busy || !r.data || (!target && !name.trim())} onClick={() => save(close)}>{t('add')}</button></>}>
      <div className="stack" data-tour-scope="metric-add-form" style={{ gap: 16 }}>{(act.err ?? r.error) && <Err e={(act.err ?? r.error)!} />}
        <Field label={t('apmDashboard')}>{(id) => <Select id={id} label={t('apmDashboard')} tour="metric-add-target" width="100%" value={target} onChange={setTo} options={[...(r.data ?? []).map((x) => ({ value: x.id, label: x.name })), { value: '', label: t('newDashboard') }]} />}</Field>
        {!target && <Field label={t('name')}>{(id) => <input id={id} className="input" data-tour="metric-add-name" autoComplete="off" maxLength={80} value={name} onChange={(e) => setName(e.target.value)} />}</Field>}
        <Field label={t('chartTitle')}>{(id) => <input id={id} className="input" data-tour="metric-add-title" autoComplete="off" maxLength={120} value={title} onChange={(e) => setTitle(e.target.value)} />}</Field></div>
    </Drawer>
  )
}
