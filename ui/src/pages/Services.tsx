import { useState, type ReactNode } from 'react'
import { Lanes, slots, type Lane } from '../chart'
import { ago, bytes, num, short, t, tf } from '../i18n'
import { qs, setParams, useApi, useLocation, useProjects, useRange, useScope, type Deploy, type Pattern } from '../lib'
import { RangePicker } from '../range'
import { Bar, Empty, Err, Head, InfoTip, Link, ProjectTag, Select } from '../ui'
import { PatternTable } from './Patterns'

interface Svc { project: string; service: string; env: string; total: string; errors: string; warnings: string; p50: number | null; p95: number | null; p99: number | null; requests: string }
interface Metric { name: string; service: string; kind: string; unit: string }
const ms = (v: number | null) => (v ? num(v) + ' ms' : '–')

export function Services() {
  const range = useRange('24h'), r = useApi<Svc[]>('/services' + qs(range)), { many } = useProjects(), one = useScope(), cross = many && !one
  return (
    <div className="page">
      <Head title={t('services')}><RangePicker fallback="24h" tour="services-range" /></Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('service')}</th><th className="num">{t('volume')}</th><th className="num">{t('errors')}</th><th className="num">{t('warnings')}</th><th className="num">{t('requests')}</th><th className="num"><span className="row" style={{ justifyContent: 'flex-end', gap: 5 }}><InfoTip text={t('p95Tip')} />p95</span></th></tr></thead><tbody>{r.data.map((s) => <tr key={s.project + s.service + s.env}><td><Link to={`/services/${encodeURIComponent(s.service)}` + qs({ ...(cross ? { in: s.project || 'default' } : {}), env: s.env, ...range })}><b>{s.service || t('empty')}</b></Link>{s.env && <span className="faint"> · {s.env}</span>}{cross && <> <ProjectTag id={s.project} /></>}</td><td className="num">{num(s.total)}</td><td className={'num' + (Number(s.errors) ? ' err' : ' faint')}>{num(s.errors)}</td><td className="num soft">{num(s.warnings)}</td><td className="num soft">{num(s.requests)}</td><td className="num">{ms(s.p95)}</td></tr>)}</tbody></table></div> : <Empty title={t('noServices')} text={t('noLogsText')} />)}</div>
    </div>
  )
}

interface Series { from: string; to: string; step: number; counts: { t: string; total: string; errors: string }[]; durations: { t: string; q: number[] }[] }
interface MetricSeries { from: string; to: string; step: number; rows: { t: string; value: number }[] }
export function ServicePage({ name }: { name: string }) {
  const { params } = useLocation(), range = useRange('24h'), env = params.get('env') ?? ''
  const q = { service: name, env, ...range }
  const s = useApi<Series>('/series' + qs(q)), from = s.data?.from, to = s.data?.to
  // Özet sayılar bütün pencereden okunur; dilimlerin yüzdeliklerinin ortalaması doğru bir yüzdelik değildir
  const now = useApi<Svc[]>(from && to ? '/services' + qs({ from, to }) : null), old = useApi<Svc[]>(from && to ? '/services' + qs({ from: new Date(2 * Date.parse(from) - Date.parse(to)).toISOString(), to: from }) : null)
  const d = useApi<Deploy[]>('/deploys' + qs({ service: name, from: range.from, to: range.to })), last = useApi<Deploy[]>('/deploys' + qs({ service: name, from: '30d' })), p = useApi<Pattern[]>('/patterns' + qs({ ...q, level: 'warn', limit: 15 })), m = useApi<Metric[]>('/metrics' + qs(range))
  const names = (m.data ?? []).filter((x) => x.service === name), [pick, setPick] = useState('')
  const metric = names.find((x) => x.name === pick) ?? names.find((x) => /memory/.test(x.name)) ?? names[0]
  const mr = useApi<MetricSeries>(metric ? '/metrics/series' + qs({ name: metric.name, service: name, ...range }) : null)
  const mine = (x: { env: string }) => !env || !x.env || x.env === env
  const sum = (r: Svc[] | undefined) => { const l = (r ?? []).filter((x) => x.service === name && mine(x)); return l.length ? { total: l.reduce((a, x) => a + Number(x.total), 0), errors: l.reduce((a, x) => a + Number(x.errors), 0), p50: l.length === 1 ? l[0].p50 : null, p95: l.length === 1 ? l[0].p95 : null } : null }
  const a = sum(now.data), b = sum(old.data), ver = last.data?.find(mine)
  const lanes: Lane[] = []
  let ts: number[] = []
  if (s.data) {
    const step = s.data.step, st = step * 1000
    ts = slots(s.data.from, s.data.to, step)
    const at = new Map(ts.map((x, i) => [x, i]))
    const fill = (empty: number, rows: { t: string; v: number }[]) => { const o = ts.map(() => empty); for (const r of rows) { const i = at.get(new Date(r.t).getTime()); if (i !== undefined) o[i] = r.v } return o }
    // Metriğin adımı daha sık olabilir; aynı eksene oturması için dilim başına ortalanır
    const mean = (rows: { t: string; value: number }[]) => { const k = ts.map(() => 0), o = ts.map(() => 0); for (const r of rows) { const i = at.get(Math.floor(new Date(r.t).getTime() / st) * st); if (i !== undefined) { o[i] += Number(r.value); k[i]++ } } return o.map((v, i) => (k[i] ? v / k[i] : NaN)) }
    const head = (title: string, n: ReactNode, unit: string, note: ReactNode, tip?: string) => <><h2 className="row" style={{ gap: 6 }}>{tip && <InfoTip text={tip} />}{title}</h2><div className="n">{n}{unit && <small>{unit}</small>}</div><div className="faint">{note}</div></>
    const was = (v: string | null) => (v === null ? '' : tf('previously', { v }))
    const errors = fill(0, s.data.counts.map((c) => ({ t: c.t, v: Number(c.errors) }))), total = fill(0, s.data.counts.map((c) => ({ t: c.t, v: Number(c.total) })))
    lanes.push({ key: 'errors', kind: 'bars', height: 96, series: [{ key: 'e', name: t('errors'), color: 'var(--error-fill)', values: errors }], head: head(t('errors'), a ? num(a.errors) : '–', '', was(b && num(b.errors))) })
    if (s.data.durations.length) {
      const p95 = fill(NaN, s.data.durations.map((c) => ({ t: c.t, v: c.q[1] }))), p50 = fill(NaN, s.data.durations.map((c) => ({ t: c.t, v: c.q[0] })))
      lanes.push({ key: 'duration', kind: 'lines', height: 96, fmt: (v) => num(Math.round(v)) + ' ms', series: [{ key: 'p95', name: 'p95', color: 'var(--accent)', values: p95, end: 'p95' }, { key: 'p50', name: t('median'), color: 'var(--other)', values: p50, end: t('median') }], head: head(t('duration'), a?.p95 ? num(Math.round(a.p95)) : '–', a?.p95 ? 'ms p95' : '', was(b?.p95 ? num(Math.round(b.p95)) + ' ms' : null), t('p95Tip')) })
    }
    lanes.push({ key: 'volume', kind: 'bars', height: 96, series: [{ key: 'v', name: t('volume'), color: 'var(--quiet)', values: total }], head: head(t('volume'), a ? num(a.total) : '–', t('lines'), was(b && num(b.total))) })
    if (metric && mr.data) {
      const rate = metric.kind === 'counter' || metric.kind === 'delta', isBytes = metric.unit === 'By', unit = [isBytes ? '' : metric.unit.replace(/^\{(.*)\}$/, '$1').replace(/^1$/, ''), rate && t('perMinute')].filter(Boolean).join(' '), end = mr.data.rows.at(-1)
      const fmt = (v: number) => (isBytes ? bytes(v) : v >= 10000 ? short(v) : num(v)) + (unit ? ' ' + unit : '')
      lanes.push({ key: 'metric', kind: 'lines', height: 96, fmt, series: [{ key: 'm', name: metric.name, color: 'var(--soft)', values: mean(mr.data.rows) }], head: <><h2>{t('metrics')}</h2><div className="n" style={{ fontSize: 20 }}>{end ? fmt(Number(end.value)) : '–'}</div><Select label={t('metrics')} tour="service-metric" value={metric.name} onChange={setPick} options={names.map((x) => ({ value: x.name, label: x.name }))} /></> })
    }
  }
  return (
    <div className="page">
      <Head title={name} extra={<>{env && <span className="tag">{env}</span>}{ver && <span className="soft">{tf('deployedAgo', { v: ver.version, t: ago(ver.time) })}</span>}</>}><RangePicker fallback="24h" tour="service-range" /><Link className="btn" data-tour="service-logs" to={'/logs' + qs({ q: `service = "${name}"${env ? ` and env = "${env}"` : ''}`, ...range })}>{t('seeLogs')}</Link><Link className="btn" data-tour="service-map" to={'/map' + qs({ service: name, env, ...range })}>{t('map')}</Link><Link className="btn" data-tour="service-traces" to={'/traces' + qs({ service: name, ...range })}>{t('traces')}</Link><Link className="btn primary" data-tour="service-incident" to={'/incident' + qs({ service: name, env })}>{t('incident')}</Link></Head>
      {s.error && <Err e={s.error} retry={s.reload} />}{mr.error && <Err e={mr.error} retry={mr.reload} />}<Bar on={s.loading} />
      {s.data && <div className="card body"><Lanes times={ts} step={s.data.step} lanes={lanes} marks={(d.data ?? []).filter(mine).map((x) => ({ at: Date.parse(x.time), label: x.version }))} onRange={(x, y) => setParams({ from: new Date(x).toISOString(), to: new Date(y).toISOString() })} />{m.data && !names.length && <p className="faint" style={{ marginTop: 14 }}>{t('noMetrics')}</p>}</div>}
      {p.error && <Err e={p.error} retry={p.reload} />}
      <div className="card">{p.data && (p.data.length ? <PatternTable rows={p.data} range={range} /> : <Empty title={t('noPatterns')} />)}</div>
    </div>
  )
}
