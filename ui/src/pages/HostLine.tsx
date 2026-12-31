import { clock, day, lasting, percent, t, tf, when } from '../i18n'
import { qs, useApi, useProjects } from '../lib'
import { Icon, Link } from '../ui'

interface Odd { kind: string; item: string; value: number; at: string }
export interface HostState { project: string; host: string; items: Odd[] }
/** Şaşan saat: kimin, ne yönde, ne kadar. Türleri sunucudaki ClockIssue anlatır. */
export interface ClockOff { project: string; host: string; service: string; kind: 'ahead' | 'behind' | 'unsure' | 'late' | 'apart' | 'all'; seconds: number; since: string | null; until: string | null; zone: boolean; moved: boolean; other: string }
const text = (x: Odd) => { const at = (day(x.at) === day(new Date().toISOString()) ? '' : day(x.at) + ' ') + clock(x.at, false).slice(0, 5); return tf(`hostOdd.${x.kind}` as 'hostOdd.disk', { item: x.item, p: percent(Math.round(x.value * 1000) / 1000), at }) }

/** Makinenin o andaki olağan dışı durumu, tek satır. Olağansa ya da makine izlenmiyorsa hiçbir şey yazmaz. */
export function HostLine({ hosts, project, at }: { hosts: string[]; project?: string; at: string }) {
  const { many } = useProjects(), names = [...new Set(hosts.filter(Boolean))].slice(0, 50)
  const r = useApi<HostState[]>(names.length ? '/hosts/at' + qs({ host: names.join(','), project: many && project ? project : '', at }) : null)
  if (!r.data?.length) return null
  const mid = Date.parse(at)
  return <HostStates list={r.data} range={{ from: new Date(mid - 30 * 60e3).toISOString(), to: new Date(mid + 10 * 60e3).toISOString() }} />
}
export function HostStates({ list, range }: { list: HostState[]; range: { from: string; to: string } }) {
  const { many } = useProjects()
  return <div className="note warn stack" style={{ gap: 4 }} role="note" aria-label={t('hostOddTitle')}>{list.slice(0, 3).map((s) => <span key={s.project + s.host} className="row" style={{ alignItems: 'flex-start' }}><span style={{ paddingTop: 2 }}><Icon n="hosts" /></span><span className="any"><Link className="link" data-tour="host-state" to={`/hosts/${encodeURIComponent(s.host)}` + qs({ in: many ? s.project : '', ...range })}>{s.host}</Link>: {s.items.map(text).join(', ')}</span></span>)}</div>
}
/** Saat sapması, bir cümle; ne zaman başladığı ve nedeni biliniyorsa ardından gelir. */
export const clockText = (x: ClockOff) => [tf(`clockOff.${x.moved && x.kind !== 'all' ? 'moved_' + x.kind : x.kind}` as 'clockOff.ahead', { size: lasting(x.seconds * 1000), other: x.other }), x.since && tf('clockSince', { at: when(x.since) }), x.until && tf('clockUntil', { at: when(x.until) }), x.zone && t('clockZone')].filter(Boolean).join(' ')
export function ClockNote({ list, named }: { list: ClockOff[]; named?: boolean }) {
  const rows = list.filter((x) => x.kind !== 'late').slice(0, 4)
  if (!rows.length) return null
  return <div className="note warn stack" style={{ gap: 4 }} role="note" aria-label={t('clockTitle')}>{rows.map((x) => <span key={[x.project, x.host, x.service].join('|')} className="row" style={{ alignItems: 'flex-start' }}><span style={{ paddingTop: 2 }}><Icon n="clock" /></span><span className="any">{named && x.kind !== 'all' && <b>{[x.host, x.service].filter(Boolean).join(' / ')}: </b>}{clockText(x)}</span></span>)}</div>
}
