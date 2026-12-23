import { num, percent, t, tf, unit } from '../i18n'
import { qs, useApi } from '../lib'
import { Checks, Field, Select } from '../ui'
import type { Host } from './Hosts'
import { NumField } from './Places'

export type HostWhat = 'down' | 'disk' | 'memory' | 'cpu' | 'container'
export interface HostSetting { what: HostWhat; hosts: string[] | null }
export interface HostSeen { total: number; bad: string[]; max: number | null }
/** Hazır seçenekler ve önerilen sınırları. */
export const HOST_WHATS: { what: HostWhat; threshold: string; minutes: number }[] = [{ what: 'down', threshold: '0', minutes: 2 }, { what: 'disk', threshold: '90', minutes: 5 }, { what: 'memory', threshold: '90', minutes: 5 }, { what: 'cpu', threshold: '90', minutes: 10 }, { what: 'container', threshold: '0', minutes: 2 }]
export const hostLimit = (w: HostWhat) => w === 'disk' || w === 'memory' || w === 'cpu'
export const hostOk = (h: HostSetting, threshold: number) => !hostLimit(h.what) || (threshold >= 1 && threshold <= 99)
export const hostCondition = (h: HostSetting | null, threshold: number, minutes: number) => !h ? '' : tf(`hostCond.${h.what}`, { x: percent(Number(threshold) / 100), m: unit(minutes, 'minute') }) + (h.hosts?.length ? ` · ${h.hosts.slice(0, 3).join(', ')}${h.hosts.length > 3 ? ` +${h.hosts.length - 3}` : ''}` : ` · ${t('hostEvery')}`)

export function HostFields({ v, project, seen, set }: { v: { host: HostSetting; threshold: string; minutes: number }; project: string; seen?: HostSeen; set: (x: Partial<{ host: HostSetting; threshold: string; minutes: number }>) => void }) {
  const h = v.host, limit = hostLimit(h.what), list = useApi<Host[]>('/hosts' + qs({ project })), picked = h.hosts ?? [], names = [...new Set([...(list.data ?? []).map((x) => x.name), ...picked])]
  return <>
    <Field label={t('hostWhat')}>{(id) => <Select id={id} label={t('hostWhat')} tour="rule-host-what" width="100%" value={h.what} onChange={(x) => { const d = HOST_WHATS.find((y) => y.what === x)!; set({ host: { ...h, what: d.what }, threshold: d.threshold, minutes: d.minutes }) }} options={HOST_WHATS.map((x) => ({ value: x.what, label: t(`hostWhat.${x.what}`) }))} />}</Field>
    <div className={limit ? 'pair even' : ''}>
      {limit && <NumField label={t('hostAbove')} unit="%" tour="rule-threshold" value={v.threshold} onChange={(threshold) => set({ threshold: threshold.slice(0, 2) })} error={v.threshold && !hostOk(h, Number(v.threshold)) ? t('err.host_percent') : undefined} />}
      {h.what !== 'disk' && <Field label={t('hostFor')} tip={t(h.what === 'down' ? 'hostForDownTip' : h.what === 'container' ? 'hostForBoxTip' : 'hostForTip')}>{(id) => <Select id={id} label={t('hostFor')} tour="rule-minutes" width="100%" value={String(v.minutes)} onChange={(x) => set({ minutes: Number(x) })} options={[...new Set([1, 2, 5, 10, 15, 30, 60, v.minutes])].filter((x) => x <= 60).sort((a, b) => a - b).map((x) => ({ value: String(x), label: unit(x, 'minute') }))} />}</Field>}
    </div>
    {names.length > 0 ? <Checks label={t('hosts')} tip={t('hostPickTip')} tour="rule-hosts" value={picked} onChange={(hosts) => set({ host: { ...h, hosts } })} items={names.map((n) => ({ id: n, label: n }))} /> : list.data && <p className="note">{t('hostNone')}</p>}
    {seen && seen.total > 0 && <p className="soft" role="status">{seen.bad.length ? tf('hostSeenBad', { n: num(seen.bad.length), list: seen.bad.slice(0, 5).join(', ') }) : t('hostSeenNone')}{seen.max !== null && ` ${tf('hostSeenMax', { p: percent(seen.max / 100) })}`}</p>}
  </>
}
