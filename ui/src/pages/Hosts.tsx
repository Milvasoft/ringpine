import { useMemo, useState, type ReactNode } from 'react'
import { ago, bytes, lasting, low, memory, num, percent, t, tf, type Key } from '../i18n'
import { qs, useApi, useLocation, setParams, useMedia, useProjects, useScope, useStored } from '../lib'
import { Bar, Empty, Err, Head, Icon, Link, ProjectTag, Segments, Select } from '../ui'
import { AddHost } from './HostAdd'
import { clockText, type ClockOff } from './HostLine'

export interface Fill { item: string; used: number; usedBytes: number | null; freeBytes: number | null }
export interface Host {
  project: string; name: string; seen: string; up: boolean; cpu: number | null; memory: number | null; memoryBytes: number | null; memoryLimit: number | null; swap: number | null; load: number | null; cores: number | null
  receive: number | null; transmit: number | null; temperature: number | null; uptime: number | null; disks: Fill[]; diskCount: number; containers: number; stopped: number; agent: string; os: string; osType: string; arch: string; clock: ClockOff | null
}
export const NEARLY = 0.9
export const rate = (v: number | null) => (v === null ? '–' : tf('hostPerSecond', { v: bytes(Math.round(v)) }))
export const degrees = (v: number | null) => (v === null ? '–' : `${num(Math.round(v))} °C`)
/** Doluluk: sayı ve ince çubuk. Sınıra yaklaşan sarıdır; anlamı yalnızca renkten okunmasın diye sayı kalınlaşır. */
export const Meter = ({ v, title }: { v: number | null; title?: string }) => v === null ? <span className="faint">–</span> : <span className={'hostmeter' + (v >= NEARLY ? ' high' : '')} title={title}><span>{percent(Math.round(v * 1000) / 1000)}</span><i aria-hidden="true"><b style={{ width: `${Math.min(100, Math.max(0, v * 100))}%` }} /></i></span>
export const Up = ({ up }: { up: boolean }) => <span className={'tag' + (up ? ' hostup' : ' new')}><i className={'dot' + (up ? ' up' : ' error')} aria-hidden="true" />{t(up ? 'hostUp' : 'hostDown')}</span>

type Col = { k: string; label: Key; of: (h: Host) => number | string | null; cell: (h: Host) => ReactNode }
const COLS: Col[] = [
  { k: 'cpu', label: 'hostCpu', of: (h) => h.cpu, cell: (h) => <Meter v={h.cpu} title={h.load !== null ? `${t('hostLoad')} ${num(h.load)}` : undefined} /> },
  { k: 'memory', label: 'hostMemory', of: (h) => h.memory, cell: (h) => <Meter v={h.memory} title={h.memoryBytes !== null && h.memoryLimit !== null ? `${memory(h.memoryBytes)} / ${memory(h.memoryLimit)}` : undefined} /> },
  { k: 'disk', label: 'hostFullest', of: (h) => h.disks[0]?.used ?? null, cell: (h) => <Meter v={h.disks[0]?.used ?? null} title={h.disks[0]?.item} /> },
  { k: 'network', label: 'hostNetwork', of: (h) => (h.receive === null ? null : h.receive + (h.transmit ?? 0)), cell: (h) => h.receive === null ? <span className="faint">–</span> : <span className="nowrap"><span title={t('hostReceived')}>↓ {rate(h.receive)}</span> <span className="soft" title={t('hostSent')}>↑ {rate(h.transmit)}</span></span> },
  { k: 'temperature', label: 'hostTemperature', of: (h) => h.temperature, cell: (h) => degrees(h.temperature) },
  { k: 'containers', label: 'hostContainers', of: (h) => h.containers, cell: (h) => h.containers ? <>{num(h.containers)}{h.stopped > 0 && <span className="faint"> {tf('hostStoppedN', { n: num(h.stopped) })}</span>}</> : <span className="faint">–</span> },
  { k: 'uptime', label: 'hostUptime', of: (h) => h.uptime, cell: (h) => (h.up && h.uptime !== null ? <span className="nowrap">{lasting(h.uptime * 1000)}</span> : <span className="faint">–</span>) },
  { k: 'agent', label: 'hostAgent', of: (h) => h.agent, cell: (h) => h.agent ? <span className="soft">{h.agent}</span> : <span className="faint">–</span> },
]

export function Hosts() {
  const r = useApi<Host[]>('/hosts', 15_000), { params } = useLocation(), { many } = useProjects(), one = useScope(), cross = many && !one, phone = useMedia('(max-width: 860px)')
  const [q, setQ] = useState(''), [sort, setSort] = useStored<{ k: string; down: boolean }>('hosts.sort', { k: 'name', down: false }), only = params.get('state') ?? 'all', add = params.has('add')
  const all = r.data ?? [], down = all.filter((h) => !h.up).length
  const rows = useMemo(() => {
    const c = COLS.find((x) => x.k === sort.k), of = (h: Host) => (c ? c.of(h) : h.name)
    return all.filter((h) => (only === 'all' || h.up === (only === 'up')) && (!q || low(`${h.name} ${h.os} ${h.project}`).includes(low(q.trim())))).sort((a, b) => {
      const x = of(a), y = of(b)
      // Ölçülmeyen değer hangi yönde sıralanırsa sıralansın sonda kalır; adla sıralamada kapalı olanlar önce gelir
      if (x === null || y === null) return Number(x === null) - Number(y === null) || a.name.localeCompare(b.name)
      const d = typeof x === 'string' ? x.localeCompare(String(y), undefined, { numeric: true }) : x - Number(y)
      return (c ? 0 : Number(a.up) - Number(b.up)) || (sort.down ? -d : d) || a.name.localeCompare(b.name)
    })
  }, [r.data, q, sort, only])
  const by = (k: string) => setSort(sort.k === k ? { k, down: !sort.down } : { k, down: k !== 'name' && k !== 'agent' })
  const th = (k: string, label: string, n = false) => <th key={k} className={n ? 'num' : ''} aria-sort={sort.k === k ? (sort.down ? 'descending' : 'ascending') : 'none'}><button type="button" className="hostsort" onClick={() => by(k)}>{label}{sort.k === k && <Icon n={sort.down ? 'down' : 'up'} s={12} />}</button></th>
  const open = (v: boolean) => setParams({ add: v ? '1' : null }, true)
  return (
    <div className="page">
      <Head title={t('hosts')} tip={t('hostsTip')}><button className="btn primary" data-tour="host-new" aria-haspopup="dialog" onClick={() => open(true)}><Icon n="plus" />{t('hostAdd')}</button></Head>
      {r.error && <Err e={r.error} retry={r.reload} />}
      {all.length > 0 && <div className="row wrap">
        <input className="input grow" style={{ minWidth: 180, maxWidth: 420 }} type="search" data-tour="hosts-search" aria-label={t('hostFind')} placeholder={t('hostFind')} autoComplete="off" spellCheck={false} value={q} onChange={(e) => setQ(e.target.value)} />
        <Segments label={t('state')} tour="hosts-state" value={only} onChange={(v) => setParams({ state: v === 'all' ? null : v }, true)} items={[{ id: 'all', label: `${t('hostAll')} ${num(all.length)}` }, { id: 'up', label: `${t('hostUp')} ${num(all.length - down)}` }, { id: 'down', label: `${t('hostDown')} ${num(down)}` }]} />
        {phone && <Select label={t('sortBy')} tour="hosts-sort" value={sort.k} onChange={(k) => k !== sort.k && by(k)} options={[{ value: 'name', label: t('name') }, ...COLS.map((c) => ({ value: c.k, label: t(c.label) }))]} />}
      </div>}
      <div className="card"><Bar on={r.loading} />{r.data && (all.length === 0 ? <Empty title={t('hostNone')} text={t('hostNoneText')}><button className="btn primary" onClick={() => open(true)}><Icon n="plus" />{t('hostAdd')}</button></Empty> : rows.length === 0 ? <Empty title={t('hostNoMatch')} /> :
        <div className="scroll"><table className="hosttable"><thead><tr>{th('name', t('name'))}{COLS.map((c) => th(c.k, t(c.label), c.k !== 'agent'))}</tr></thead><tbody>{rows.map((h) => <tr key={h.project + '|' + h.name}>
          <td><span className="row wrap" style={{ gap: '2px 8px' }}><Link to={`/hosts/${encodeURIComponent(h.name)}` + qs(cross ? { in: h.project } : {})}><b className="any">{h.name}</b></Link><Up up={h.up} />{h.clock && <span className="tag grew" title={clockText(h.clock)}>{t('clockTag')}</span>}{cross && <ProjectTag id={h.project} />}</span>{!h.up && <small className="faint">{tf('hostLastSeen', { ago: ago(h.seen) })}</small>}</td>
          {COLS.map((c) => <td key={c.k} className={c.k === 'agent' ? '' : 'num'} data-label={t(c.label)}>{c.cell(h)}</td>)}
        </tr>)}</tbody></table></div>)}</div>
      {add && <AddHost known={r.data} reload={r.reload} onClose={() => open(false)} />}
    </div>
  )
}
