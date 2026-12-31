import { useState, type ReactNode } from 'react'
import { Lanes, slots, type Lane, type Series } from '../chart'
import { ago, bytes, clock, day, fine, lasting, memory as ram, num, percent, t, tf, when } from '../i18n'
import { go, qs, quote, setParams, useApi, useLocation, useRange, type Deploy } from '../lib'
import { send, useAct, useCan } from '../me'
import { RangePicker } from '../range'
import { Bar, Confirm, Drawer, Empty, Err, Head, InfoTip, Link, Menu, ProjectTag } from '../ui'
import { ClockNote } from './HostLine'
import { degrees, Meter, rate, Up, type Host } from './Hosts'

interface Curve { metric: string; item: string; part: string; points: [number, number | null, number | null][] }
interface SeriesData { from: string; to: string; step: number; series: Curve[] }
interface Container { project: string; host: string; name: string; service: string; image: string; state: string; health: string; running: boolean; seen: string; cpu: number | null; memory: number | null; memoryLimit: number | null; receive: number | null; transmit: number | null; uptime: number | null; restarts: number | null; id: string }

const COLORS = ['var(--c1)', 'var(--c2)', 'var(--c3)', 'var(--c4)', 'var(--c5)', 'var(--c6)', 'var(--c7)']
const cpuText = (v: number) => tf('hostCoresN', { n: fine(v) })

/** Bir ölçümün eğrileri ortak zaman eksenine oturtulur; birden çok parça (kart, disk) toplanır. */
function useCurves(d: SeriesData | undefined) {
  const times = d ? slots(d.from, d.to, d.step) : [], at = new Map(times.map((x, i) => [x, i]))
  const of = (metric: string, part?: string, item?: string) => (d?.series ?? []).filter((c) => c.metric === metric && (part === undefined || c.part === part) && (item === undefined || c.item === item))
  const sum = (list: Curve[]) => { const o = times.map(() => NaN); for (const c of list) for (const [x, v] of c.points) { const i = at.get(x); if (i !== undefined && v !== null) o[i] = (Number.isFinite(o[i]) ? o[i] : 0) + v } return o }
  return { times, of, sum }
}
const last = (v: number[]) => v.findLast((x) => Number.isFinite(x)) ?? null
const some = (v: number[]) => v.some((x) => Number.isFinite(x))

/** Şeridin solundaki başlık: ad, son değer ve birden çok çizgi varsa renk anahtarı. */
function head(title: string, value: string, series: Series[], fmt: (v: number) => string, tip?: string): ReactNode {
  return <><h2 className="row" style={{ gap: 6 }}>{tip && <InfoTip text={tip} />}{title}</h2>{series.length > 1 ? <ul className="hostkey">{series.map((s) => { const v = last(s.values); return <li key={s.key}><i style={{ background: s.color }} aria-hidden="true" /><span className="cut" title={s.name}>{s.name}</span><b>{v === null ? '–' : fmt(v)}</b></li> })}</ul> : <div className="n">{value}</div>}</>
}
function lane(key: string, title: string, series: Series[], fmt: (v: number) => string, tip?: string): Lane | null {
  const l = series.filter((s) => some(s.values))
  if (!l.length) return null
  const v = last(l[0].values)
  return { key, kind: 'lines', height: Math.max(96, l.length > 1 ? 24 + 22 * l.length : 0), fmt, series: l, head: head(title, v === null ? '–' : fmt(v), l, fmt, tip) }
}
const zoom = (x: number, y: number) => setParams({ from: new Date(x).toISOString(), to: new Date(y).toISOString() })

/** Grafikte tıklanan an: o dakikanın loglarına geçiş. */
function Moment({ at, step, q, onClose }: { at: number; step: number; q: string; onClose: () => void }) {
  const from = new Date(at).toISOString(), to = new Date(at + step * 1000).toISOString()
  return <div className="note row wrap" role="status"><span className="grow">{day(from)} {clock(from, false).slice(0, 5)}</span><Link className="btn small primary" data-tour="host-minute-logs" to={'/logs' + qs({ q, from, to })}>{t(step <= 60 ? 'hostMinuteLogs' : 'hostTimeLogs')}</Link><button className="btn small" onClick={() => zoom(at - 5 * step * 1000, at + 6 * step * 1000)}>{t('hostZoom')}</button><button className="btn small ghost" onClick={onClose}>{t('close')}</button></div>
}

export function HostPage({ name }: { name: string }) {
  const { params } = useLocation(), range = useRange('1h'), can = useCan(), act = useAct(), key = { host: name }, box = params.get('container')
  const h = useApi<Host>('/hosts/one' + qs(key), 15_000), s = useApi<SeriesData>('/hosts/series' + qs({ ...key, ...range }), 60_000), cs = useApi<Container[]>('/hosts/containers' + qs(key), 15_000), sv = useApi<{ project: string; service: string; lines: number; errors: number }[]>('/hosts/services' + qs({ ...key, ...range })), dep = useApi<Deploy[]>('/deploys' + qs(range))
  const [pick, setPick] = useState<number | null>(null), [del, setDel] = useState(false), { times, of, sum } = useCurves(s.data), d = h.data
  // Yalnızca bu makinede çalışan servislerin sürümleri; başka makinenin deploy'u burada yanıltır
  const here = new Set([...(cs.data ?? []).map((c) => c.service), ...(sv.data ?? []).map((x) => x.service)]), marks = (dep.data ?? []).filter((x) => here.has(x.service)).map((x) => ({ at: Date.parse(x.time), label: `${x.service} ${x.version}` }))
  const share = (used: number[], all: number[]) => used.map((v, i) => (all[i] ? v / all[i] : NaN))
  const memory = () => { const m = sum(of('system.memory.utilization')); return some(m) ? m : share(sum(of('system.memory.usage', 'used')), sum(of('system.memory.limit'))) }
  // Renk diske aittir: sıralama değişse de aynı disk aynı renkte kalır. En dolu yedisi çizilir, hepsi aşağıdaki listededir
  const mounts = (d?.disks ?? []).slice(0, 7).map((x) => x.item).sort()
  const fill = (m: string) => { const u = sum(of('system.filesystem.utilization', undefined, m)); return some(u) ? u : share(sum(of('system.filesystem.usage', 'used', m)), sum(of('system.filesystem.usage', undefined, m).filter((c) => c.part !== 'reserved'))) }
  const devices = [...new Set(of('system.disk.io').map((c) => c.item))], disk = (part: string) => sum(of('system.disk.io', part).filter((c) => !partOf(c.item, devices)))
  const net = (part: string) => sum(of('system.network.io', part))
  const heat = [...new Set(of('hw.temperature').map((c) => c.item))].sort(), hot = heat.map((x) => ({ x, max: Math.max(...sum(of('hw.temperature', undefined, x)).filter(Number.isFinite), -1e9) })).sort((a, b) => b.max - a.max).slice(0, 5).map((x) => x.x).sort()
  const gpus = [...new Set(of('hw.gpu.utilization').map((c) => c.item))].sort(), one = (k: string, n: string, color: string, values: number[]): Series => ({ key: k, name: n, color, values })
  const lanes = [
    lane('cpu', t('hostCpu'), [one('cpu', t('hostCpu'), 'var(--c1)', sum(of('system.cpu.utilization')))], percent),
    lane('load', t('hostLoad'), [['1m', 1], ['5m', 5], ['15m', 15]].map(([k, m], i) => one(`l${k}`, tf('hostLoadN', { n: m }), COLORS[i], sum(of(`system.cpu.load_average.${k}`)))), num, d?.cores ? tf('hostLoadTip', { n: num(d.cores) }) : undefined),
    lane('memory', t('hostMemory'), [one('mem', t('hostMemory'), 'var(--c1)', memory()), one('swap', t('hostSwap'), 'var(--c2)', share(sum(of('system.paging.usage', 'used')), sum(of('system.paging.usage'))))], percent),
    lane('disk', t('hostDisks'), mounts.map((m, i) => one('d' + m, m, COLORS[i], fill(m))), percent),
    lane('io', t('hostDiskSpeed'), [one('read', t('hostRead'), 'var(--c1)', disk('read')), one('write', t('hostWritten'), 'var(--c2)', disk('write'))], rate),
    lane('net', t('hostNetwork'), [one('rx', t('hostReceived'), 'var(--c1)', net('receive')), one('tx', t('hostSent'), 'var(--c2)', net('transmit'))], rate),
    lane('heat', t('hostTemperature'), hot.map((x, i) => one('t' + x, x || t('hostTemperature'), COLORS[i], sum(of('hw.temperature', undefined, x)))), degrees),
    lane('gpu', t('hostGpu'), gpus.slice(0, 7).map((x, i) => one('g' + x, x || t('hostGpu'), COLORS[i], sum(of('hw.gpu.utilization', undefined, x)))), percent),
    lane('gpumem', t('hostGpuMemory'), gpus.slice(0, 7).map((x, i) => one('gm' + x, x || t('hostGpu'), COLORS[i], sum(of('hw.gpu.memory.usage', undefined, x)))), ram),
  ].filter((x) => x !== null)
  const q = `host = ${quote(name)}`, open = cs.data?.find((c) => c.name === box)
  return (
    <div className="page">
      <Head title={name} extra={d && <><Up up={d.up} /><ProjectTag id={d.project} />{!d.up && <span className="soft">{tf('hostLastSeen', { ago: ago(d.seen) })}</span>}</>}>
        <RangePicker fallback="1h" tour="host-range" /><Link className="btn" data-tour="host-logs" to={'/logs' + qs({ q, ...range })}>{t('seeLogs')}</Link>{can('alerts.write') && <Link className="btn" data-tour="host-alert" to={'/alerts' + qs({ host: name })}>{t('hostAlert')}</Link>}
        {can('settings.manage') && d && !d.up && <Menu className="btn icon" label={t('hostMore')} icon="settings" tour="host-more" hide items={[{ label: t('hostRemove'), icon: 'trash', danger: true, tour: 'host-remove', run: () => setDel(true) }]} />}
      </Head>
      {(h.error ?? s.error ?? act.err) && <Err e={(h.error ?? s.error ?? act.err)!} retry={() => { h.reload(); s.reload() }} />}<Bar on={h.loading || s.loading} />
      {d?.clock && <ClockNote list={[d.clock]} />}
      {d && <dl className="hostfacts card">{([[t('hostOs'), d.os || d.osType], [t('hostCores'), d.cores !== null && `${num(d.cores)}${d.arch ? ` (${d.arch})` : ''}`], [t('hostMemory'), d.memoryLimit !== null && ram(d.memoryLimit)], [t('hostUptime'), d.up && d.uptime !== null && lasting(d.uptime * 1000)], [t('hostAgent'), d.agent]] as [string, string | false][]).filter((x) => x[1]).map(([k, v]) => <div key={k}><dt>{k}</dt><dd className="any">{v}</dd></div>)}</dl>}
      {s.data && <div className="card body stack">{lanes.length ? <Lanes times={times} step={s.data.step} lanes={lanes} marks={marks} onRange={zoom} onPick={setPick} /> : <Empty title={t('hostNoData')} text={t('hostNoDataText')} />}{pick !== null ? <Moment at={pick} step={s.data.step} q={q} onClose={() => setPick(null)} /> : lanes.length > 0 && <p className="faint small">{t('hostPickHint')}</p>}</div>}
      <div className="half">
        {d && d.disks.length > 0 && <div className="card"><header><h2>{t('hostDisks')}</h2></header><ul className="hostdisks">{d.disks.map((x) => <li key={x.item}><span className="mono any">{x.item}</span><Meter v={x.used} /><span className="faint num">{x.freeBytes !== null && tf('hostFree', { v: bytes(x.freeBytes) })}</span></li>)}</ul></div>}
        <div className="card"><header><InfoTip text={t('hostServicesTip')} /><h2>{t('hostServices')}</h2></header><Bar on={sv.loading} />{sv.error && <div className="body"><Err e={sv.error} retry={sv.reload} /></div>}{sv.data && (sv.data.length ? <ul className="hostdisks">{sv.data.map((x) => <li key={x.project + x.service}><Link className="any" to={`/services/${encodeURIComponent(x.service)}` + qs({ in: x.project, ...range })}><b>{x.service || t('empty')}</b></Link><span className="faint num">{num(x.lines)} {t('lines')}</span><span className={'num ' + (Number(x.errors) ? 'err' : 'faint')}>{tf('hostErrorsN', { n: num(x.errors) })}</span></li>)}</ul> : <p className="body soft">{t('hostNoServices')}</p>)}</div>
      </div>
      {(cs.error || (cs.data?.length ?? 0) > 0) && <div className="card"><header><h2>{t('hostContainers')}</h2></header>{cs.error && <div className="body"><Err e={cs.error} retry={cs.reload} /></div>}{cs.data && <Containers rows={cs.data} onOpen={(c) => setParams({ container: c.name })} />}</div>}
      {box && cs.data && (open ? <ContainerDrawer c={open} range={range} marks={marks.filter((m) => m.label.startsWith(open.service + ' '))} onClose={() => setParams({ container: null })} /> : null)}
      {del && <Confirm text={tf('hostRemoveAsk', { name })} yes={t('hostRemove')} onYes={async () => { if (await act.run(() => send('DELETE', '/hosts' + qs(key)))) go('/hosts') }} onClose={() => setDel(false)} />}
    </div>
  )
}
/** sda1, sda'nın içindedir; ikisi birden toplanırsa her bayt iki kez sayılır. */
const partOf = (d: string, all: string[]) => all.some((x) => x && x !== d && d.startsWith(x) && (/\d$/.test(x) ? /^p\d+$/ : /^\d+$/).test(d.slice(x.length)))

export const StateTag = ({ c }: { c: Container }) => <span className={'tag' + (c.state === 'restarting' || c.health === 'unhealthy' ? ' grew' : '')}><i className={'dot' + (c.running && c.health !== 'unhealthy' ? ' up' : c.state === 'restarting' || c.health === 'unhealthy' ? ' warn' : '')} aria-hidden="true" />{({ running: t('hostRunning'), exited: t('hostExited'), stopped: t('hostExited'), created: t('hostCreated'), paused: t('hostPaused'), restarting: t('hostRestarting'), gone: t('hostGone') } as Record<string, string>)[c.state] ?? c.state}{c.health === 'unhealthy' && `, ${t('hostUnhealthy')}`}</span>
function Containers({ rows, onOpen }: { rows: Container[]; onOpen: (c: Container) => void }) {
  return <div className="scroll"><table className="hosttable"><thead><tr><th>{t('name')}</th><th>{t('state')}</th><th className="num"><span className="row" style={{ justifyContent: 'flex-end', gap: 5 }}><InfoTip text={t('hostBoxCpuTip')} />{t('hostCpu')}</span></th><th className="num">{t('hostMemory')}</th><th className="num">{t('hostNetwork')}</th><th className="num">{t('hostRestarts')}</th><th className="num">{t('hostUptime')}</th></tr></thead><tbody>{rows.map((c) => <tr key={c.name} className="open" onClick={() => onOpen(c)}>
    <td><button className="link plain any" onClick={(e) => { e.stopPropagation(); onOpen(c) }}>{c.name}</button><small className="faint any">{c.image}</small></td><td data-label={t('state')}><StateTag c={c} /></td>
    <td className="num" data-label={t('hostCpu')}>{c.cpu === null || !c.running ? '–' : cpuText(c.cpu)}</td><td className="num" data-label={t('hostMemory')}>{c.memory === null || !c.running ? '–' : <span title={c.memoryLimit ? `${ram(c.memory)} / ${ram(c.memoryLimit)}` : undefined}>{ram(c.memory)}</span>}</td>
    <td className="num nowrap" data-label={t('hostNetwork')}>{c.receive === null || !c.running ? '–' : <>↓ {rate(c.receive)} <span className="soft">↑ {rate(c.transmit)}</span></>}</td><td className={'num' + (c.restarts ? '' : ' faint')} data-label={t('hostRestarts')}>{c.restarts === null ? '–' : num(c.restarts)}</td><td className="num nowrap" data-label={t('hostUptime')}>{c.running && c.uptime !== null ? lasting(c.uptime * 1000) : '–'}</td></tr>)}</tbody></table></div>
}

function ContainerDrawer({ c, range, marks, onClose }: { c: Container; range: { from: string; to: string }; marks: { at: number; label: string }[]; onClose: () => void }) {
  const s = useApi<SeriesData>('/hosts/series' + qs({ host: c.host, container: c.name, ...range }), 60_000), { times, of, sum } = useCurves(s.data), [pick, setPick] = useState<number | null>(null)
  // Ajanın topladığı loglarda kapsayıcının adı, uygulamanın kendi yolladıklarında makine adı olarak kapsayıcının kimliği yazar
  const q = [`container.name = ${quote(c.name)}`, c.id && `host = ${quote(c.id)}`].filter(Boolean).join(' or '), one = (k: string, n: string, color: string, values: number[]): Series => ({ key: k, name: n, color, values })
  const lanes = [
    lane('cpu', t('hostCpu'), [one('cpu', t('hostCpu'), 'var(--c1)', sum(of('container.cpu.utilization')))], cpuText, t('hostBoxCpuTip')),
    lane('memory', t('hostMemory'), [one('mem', t('hostMemory'), 'var(--c1)', sum(of('container.memory.usage')))], ram),
    lane('net', t('hostNetwork'), [one('rx', t('hostReceived'), 'var(--c1)', sum(of('container.network.io', 'receive'))), one('tx', t('hostSent'), 'var(--c2)', sum(of('container.network.io', 'transmit')))], rate),
  ].filter((x) => x !== null)
  return <Drawer title={c.name} onClose={onClose}><div className="stack" data-tour-scope="container" style={{ gap: 16 }}>
    <div className="row wrap"><StateTag c={c} /><span className="grow" /><Link className="btn" data-tour="container-logs" to={'/logs' + qs({ q, ...range })}>{t('seeLogs')}</Link><Link className="btn" data-tour="container-service" to={`/services/${encodeURIComponent(c.service)}` + qs(range)}>{t('service')}</Link></div>
    {s.error && <Err e={s.error} retry={s.reload} />}<Bar on={s.loading} />
    {s.data && (lanes.length ? <Lanes times={times} step={s.data.step} lanes={lanes} marks={marks} onRange={zoom} onPick={setPick} /> : <Empty title={t('hostNoData')} />)}
    {pick !== null && s.data && <Moment at={pick} step={s.data.step} q={q} onClose={() => setPick(null)} />}
    <dl className="props">{([[t('hostImage'), c.image], [t('service'), c.service], [t('hostMemoryLimit'), c.memoryLimit && ram(c.memoryLimit)], [t('hostRestarts'), c.restarts !== null && num(c.restarts)], [t('hostUptime'), c.running && c.uptime !== null && lasting(c.uptime * 1000)], ['ID', c.id], [t('hostSeen'), when(c.seen)]] as [string, string | false | null][]).filter((x) => x[1]).map(([k, v]) => <div key={k}><dt>{k}</dt><dd className="any">{v}</dd></div>)}</dl>
  </div></Drawer>
}
