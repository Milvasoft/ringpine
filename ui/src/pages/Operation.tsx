import { useRef, useState } from 'react'
import { Lanes, slots } from '../chart'
import { clock, day, fine, lasting, num, percent, t, tf, when } from '../i18n'
import { go, qs, setParams, useApi, useLocation, useRange, type Deploy } from '../lib'
import { RangePicker } from '../range'
import { Bar, Empty, Err, Head, Icon, InfoTip, Link, Select } from '../ui'
import { dur } from '../units'

interface Total { n: string; f: string; q: (number | null)[]; mean: number | null; slowest: number | null }
interface Data { from: string; to: string; step: number; total: Total; before: Total; series: { t: string; n: string; f: string; q: number[] }[]; heat: { t: string; b: number; n: string; f: string }[] }
interface Trace { trace_id: string; ts: string; name: string; duration_ms: number; status: string; errors: string; env: string }

const ms = (v: number | null | undefined) => (typeof v === 'number' && Number.isFinite(v) ? dur(v) : '–')
const share = (x: Total) => Number(x.f) / Math.max(1, Number(x.n))
const utc = (s: string) => (/[Z+]/.test(s.slice(10)) ? s : s.replace(' ', 'T') + 'Z')

export function OperationPage() {
  const { params } = useLocation(), range = useRange('1h'), service = params.get('service') ?? '', name = params.get('name') ?? '', env = params.get('env') ?? '', q = { service, name, env, ...range }
  const r = useApi<Data>(name ? '/operation' + qs(q) : null), d = r.data, zoom = (a: number, b: number) => setParams({ from: new Date(a).toISOString(), to: new Date(b).toISOString() })
  const traces = (more: Record<string, string>) => '/traces' + qs({ service, operation: name, ...range, ...more }), minutes = d ? (Date.parse(d.to) - Date.parse(d.from)) / 60e3 : 1
  const times = d ? slots(d.from, d.to, d.step) : [], at = new Map(times.map((x, i) => [x, i])), fill = (f: (x: Data['series'][0]) => number, none: number) => { const v = times.map(() => none); for (const x of d?.series ?? []) { const i = at.get(Date.parse(utc(x.t))); if (i !== undefined) v[i] = f(x) } return v }
  const before = (now: number, was: number, show: (v: number) => string) => <span className="faint">{Number(d!.before.n) ? tf('previously', { v: show(was) }) + (was > 0 ? ` (${now >= was ? '+' : ''}${percent((now - was) / was)})` : '') : t('noBefore')}</span>
  return (
    <div className="page">
      <Head title={name || t('operation')} tip={t('apmOperationTip')} extra={service && <Link className="tag" to={`/services/${encodeURIComponent(service)}` + qs(range)}>{service}</Link>}><RangePicker fallback="1h" tour="operation-range" /><Link className="btn" data-tour="operation-traces" to={traces({})}><Icon n="traces" />{t('apmSeeTraces')}</Link></Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      {!name || (d && !Number(d.total.n) && !Number(d.before.n)) ? <div className="card"><Empty title={t('noTracesMatch')} text={t('noLogsText')}><Link className="btn" to="/traces?tab=operations">{t('operations')}</Link></Empty></div> : <>
        <div className="grid4">{d && <>
          <div className="card stat"><span className="cap">{t('apmRate')}</span><b>{fine(Number(d.total.n) / minutes)}{t('apmPerMin')}</b>{before(Number(d.total.n), Number(d.before.n), (v) => fine(v / minutes) + t('apmPerMin'))}</div>
          <div className="card stat"><span className="cap">{t('errors')}</span><b className={share(d.total) >= 0.01 ? 'err' : ''}>{percent(share(d.total))}</b> <span className="faint">{num(d.total.f)} / {num(d.total.n)}{Number(d.before.n) > 0 && `, ${tf('previously', { v: percent(share(d.before)) })}`}</span></div>
          <div className="card stat"><span className="cap">{t('median')}</span><b>{ms(d.total.q[0])}</b>{before(d.total.q[0] ?? 0, d.before.q[0] ?? 0, dur)}</div>
          <div className="card stat"><span>p95</span><b>{ms(d.total.q[1])}</b>{before(d.total.q[1] ?? 0, d.before.q[1] ?? 0, dur)}</div></>}</div>
        <div className="card body" style={{ minHeight: 300 }}><Bar on={r.loading} />{d && <Lanes times={times} step={d.step} onRange={zoom} lanes={[
          { key: 'n', kind: 'bars', height: 64, head: <><b>{t('requestsTab')}</b> <span className="faint">{t('apmPerStep')}</span></>, series: [{ key: 'e', name: t('errors'), color: 'var(--error-fill)', values: fill((x) => Number(x.f), 0) }, { key: 'o', name: t('apmSucceeded'), color: 'var(--quiet)', values: fill((x) => Number(x.n) - Number(x.f), 0) }] },
          { key: 'd', kind: 'lines', height: 120, fmt: dur, head: <><b>{t('duration')}</b> <span className="faint">p50, p95, p99</span></>, series: [0, 1, 2].map((i) => ({ key: String(i), name: ['p50', 'p95', 'p99'][i], color: `var(--c${i + 1})`, values: fill((x) => x.q[i], NaN) })) }]}
          legend={<><span><i className="dot error" />{t('errors')}</span><span><i className="dot" />{t('apmSucceeded')}</span>{['p50', 'p95', 'p99'].map((x, i) => <span key={x}><i className="dot" style={{ background: `var(--c${i + 1})` }} />{x}</span>)}</>} />}</div>
        {d && d.heat.length > 0 && <Heat d={d} times={times} onPick={(a, b, min) => go(traces({ from: new Date(a).toISOString(), to: new Date(b).toISOString(), min: String(Math.floor(min)), sort: 'slow' }))} />}
        <AroundDeploy service={service} name={name} env={env} />
        <div className="two even"><Samples title={t('apmSlowestOnes')} path={'/traces' + qs({ service, operation: name, ...range, sort: 'slow', limit: 10 })} more={traces({ sort: 'slow' })} /><Samples title={t('apmFailedOnes')} path={'/traces' + qs({ service, operation: name, ...range, errors: 'true', limit: 10 })} more={traces({ errors: '1' })} /></div></>}
    </div>
  )
}

/** Süre dağılımı: her sütun bir zaman dilimi, her satır bir süre aralığı; renk koyulaştıkça istek çoktur. İki tepe varsa ortalama değil bu resim gösterir. */
function Heat({ d, times, onPick }: { d: Data; times: number[]; onPick: (from: number, to: number, min: number) => void }) {
  const [table, setTable] = useState(false), [cell, setCell] = useState<{ i: number; b: number } | null>(null), box = useRef<HTMLDivElement>(null)
  const at = new Map(times.map((x, i) => [x, i])), low = Math.min(...d.heat.map((x) => x.b)), high = Math.max(low + 3, ...d.heat.map((x) => x.b)), rows = high - low + 1, n = times.length, most = Math.max(...d.heat.map((x) => Number(x.n)))
  const cells = d.heat.map((x) => ({ i: at.get(Date.parse(utc(x.t))) ?? -1, b: x.b, n: Number(x.n), f: Number(x.f) })).filter((x) => x.i >= 0), H = Math.max(9, Math.min(18, Math.floor(260 / rows)))
  const edge = (b: number) => (b <= -7 ? 0 : 2 ** (b / 2)), span = (b: number) => `${dur(edge(b))} – ${dur(2 ** ((b + 1) / 2))}`, tone = (v: number) => `color-mix(in srgb, var(--c1) ${Math.round(14 + 86 * Math.sqrt(v / most))}%, var(--surface))`
  const now = cell && cells.find((x) => x.i === cell.i && x.b === cell.b), sums = [...d.heat.reduce((m, x) => m.set(x.b, [(m.get(x.b)?.[0] ?? 0) + Number(x.n), (m.get(x.b)?.[1] ?? 0) + Number(x.f)]), new Map<number, number[]>())].sort((a, b) => b[0] - a[0]), all = sums.reduce((s, [, x]) => s + x[0], 0)
  const place = (e: React.MouseEvent) => { const r = box.current!.getBoundingClientRect(); return { i: Math.max(0, Math.min(n - 1, Math.floor(((e.clientX - r.left) / r.width) * n))), b: high - Math.max(0, Math.min(rows - 1, Math.floor((e.clientY - r.top) / H))) } }
  const open = (c: { i: number; b: number }) => onPick(times[c.i], times[c.i] + d.step * 1000, edge(c.b))
  const keys = (e: React.KeyboardEvent) => {
    const m = ({ ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, 1], ArrowDown: [0, -1] } as Record<string, number[]>)[e.key], c = cell ?? { i: n - 1, b: high }
    if (m) { e.preventDefault(); setCell({ i: Math.max(0, Math.min(n - 1, c.i + m[0])), b: Math.max(low, Math.min(high, c.b + m[1])) }) } else if (e.key === 'Enter' && now) open(now)
  }
  const label = (b: number) => dur(edge(b)), every = Math.max(1, Math.ceil(rows / 7)), stamp = (x: number) => { const s = new Date(x).toISOString(); return n * d.step > 36 * 3600 ? day(s) : clock(s, false).slice(0, 5) }
  return (
    <section className="card"><header><h2>{t('apmDistribution')}</h2><InfoTip text={t('apmDistributionTip')} /><span className="grow" /><button className="btn ghost small icon" aria-pressed={table} aria-label={table ? t('chartView') : t('tableView')} title={table ? t('chartView') : t('tableView')} onClick={() => setTable(!table)}><Icon n={table ? 'chart' : 'table'} s={14} /></button></header>
      <div className="body">{table ? <table><thead><tr><th>{t('duration')}</th><th className="num">{t('count')}</th><th className="num">{t('apmShare')}</th><th className="num">{t('errors')}</th></tr></thead><tbody>{sums.map(([b, [c, f]]) => <tr key={b}><td>{span(b)}</td><td className="num">{num(c)}</td><td className="num">{percent(c / all)}</td><td className={'num' + (f ? ' err' : ' faint')}>{num(f)}</td></tr>)}</tbody></table>
        : <div className="heat"><div className="heaty" style={{ height: rows * H }} aria-hidden="true">{Array.from({ length: rows }, (_, k) => high - k).map((b, k) => k % every === 0 && <span key={b} style={{ top: k * H + H - 8 }}>{label(b)}</span>)}</div>
          <div ref={box} className="heatbox" style={{ height: rows * H }} tabIndex={0} role="group" aria-label={now ? `${stamp(times[now.i])}, ${span(now.b)}: ${num(now.n)}` : t('apmHeatKeys')} aria-live="polite" onKeyDown={keys} onMouseMove={(e) => setCell(place(e))} onMouseLeave={() => setCell(null)} onBlur={() => setCell(null)} onClick={(e) => { const c = place(e), x = cells.find((y) => y.i === c.i && y.b === c.b); if (x) open(x) }}>
            {cells.map((x) => <i key={x.i + ':' + x.b} style={{ left: `${(100 * x.i) / n}%`, width: `calc(${100 / n}% - 1px)`, top: (high - x.b) * H, height: H - 1, background: tone(x.n) }} />)}
            {cell && <i className="heatat" style={{ left: `${(100 * cell.i) / n}%`, width: `calc(${100 / n}% - 1px)`, top: (high - cell.b) * H, height: H - 1 }} />}
            {cell && now && <div className="ctip" style={{ top: Math.min((high - cell.b) * H + H + 6, rows * H - 30), ...(cell.i > n / 2 ? { right: `calc(${100 - (100 * cell.i) / n}% + 8px)` } : { left: `calc(${(100 * (cell.i + 1)) / n}% + 8px)` }) }}><b>{when(new Date(times[cell.i]).toISOString())}</b><div><span>{t('duration')}</span><span>{span(cell.b)}</span></div><div><span>{t('requestsTab')}</span><span>{num(now.n)}</span></div>{now.f > 0 && <div><span>{t('errors')}</span><span>{num(now.f)}</span></div>}</div>}
          </div>
          <div className="heatx faint" aria-hidden="true"><span>{stamp(times[0])}</span><span>{stamp(times[Math.floor(n / 2)])}</span><span>{stamp(times[n - 1])}</span></div>
          <div className="heatkey faint" aria-hidden="true"><span>1</span>{[0.05, 0.2, 0.45, 0.7, 1].map((x) => <i key={x} style={{ background: tone(x * most) }} />)}<span>{num(most)}</span></div></div>}</div>
    </section>
  )
}

function AroundDeploy({ service, name, env }: { service: string; name: string; env: string }) {
  const r = useApi<Deploy[]>('/deploys' + qs({ service, from: '30d' })), list = (r.data ?? []).filter((x) => !env || !x.env || x.env === env).sort((a, b) => Date.parse(b.time) - Date.parse(a.time)).slice(0, 50)
  const [at, setAt] = useState(''), now = list.find((x) => x.time === at) ?? list[0], c = useApi<{ seconds: number; before: Total; after: Total }>(now ? '/operation/deploy' + qs({ service, name, env: env || now.env, at: now.time }) : null), d = c.data
  if (!r.data || !list.length) return null
  const row = (label: string, a: number | null, b: number | null, show: (v: number) => string, worse: (change: number) => boolean) => { const change = a && b !== null ? (b - a) / a : null; return <tr key={label}><td>{label}</td><td className="num">{a === null ? '–' : show(a)}</td><td className="num">{b === null ? '–' : show(b)}</td><td className={'num' + (change !== null && worse(change) ? ' err' : ' soft')}>{change === null ? '–' : `${change > 0 ? '+' : ''}${percent(change)}`}</td></tr> }
  const each = (x: Total) => (Number(x.n) * 60) / d!.seconds, up = (v: number) => v > 0.2
  return (
    <section className="card"><header className="wrap"><h2>{t('apmAroundDeploy')}</h2><InfoTip text={t('apmAroundDeployTip')} /><span className="grow" /><Select label={t('apmDeploy')} tour="operation-deploy" value={now.time} onChange={setAt} options={list.map((x) => ({ value: x.time, label: x.version || x.commit.slice(0, 8), note: when(x.time) }))} /></header>
      <Bar on={c.loading} />{c.error ? <div className="body"><Err e={c.error} retry={c.reload} /></div> : d && <div className="scroll"><table><thead><tr><th><span className="faint">{tf('apmEachSide', { time: lasting(d.seconds * 1000) })}</span></th><th className="num">{t('before')}</th><th className="num">{t('apmAfter')}</th><th className="num">{t('apmChange')}</th></tr></thead><tbody>
        {row(t('apmRate'), each(d.before), each(d.after), (v) => fine(v) + t('apmPerMin'), () => false)}
        {row(t('errors'), Number(d.before.n) ? share(d.before) : null, Number(d.after.n) ? share(d.after) : null, percent, up)}
        {['p50', 'p95', 'p99'].map((x, i) => row(x, d.before.q[i] ?? null, d.after.q[i] ?? null, dur, up))}</tbody></table></div>}
    </section>
  )
}

function Samples({ title, path, more }: { title: string; path: string; more: string }) {
  const r = useApi<Trace[]>(path), max = Math.max(1, ...(r.data ?? []).map((x) => x.duration_ms))
  return <section className="card"><header><h2 className="grow">{title}</h2><Link className="link" to={more}>{t('apmAll')}</Link></header><Bar on={r.loading} />{r.error ? <div className="body"><Err e={r.error} retry={r.reload} /></div> : r.data && (r.data.length ? <div className="scroll"><table><tbody>{r.data.map((x) => <tr key={x.trace_id}><td className="nowrap"><Link className="link plain" to={`/traces/${encodeURIComponent(x.trace_id)}`}>{when(x.ts)}</Link></td><td className="faint">{x.env}</td><td style={{ width: '45%' }}><div className="durbar"><i className={Number(x.errors) ? 'error' : ''} style={{ width: `${Math.max(1, (100 * x.duration_ms) / max)}%` }} /></div><span className="mono">{dur(x.duration_ms)}</span></td></tr>)}</tbody></table></div> : <p className="faint body">{t('none')}</p>)}</section>
}
