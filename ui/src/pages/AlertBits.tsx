import { t, tf, unit } from '../i18n'
import { setParams, useLocation } from '../lib'
import { useCan } from '../me'
import { Checks, Field, Icon, Select, Switch, Tabs } from '../ui'

export type AlertTab = 'rules' | 'maintenance' | 'reports'
export const useAlertTab = (): AlertTab => { const v = useLocation().params.get('tab'), can = useCan(); return v === 'maintenance' ? v : v === 'reports' && can('alerts.write') ? v : 'rules' }
export function AlertTabs() {
  const tab = useAlertTab(), can = useCan()
  return <Tabs value={tab} items={[{ id: 'rules', label: t('notifyTabRules'), tour: 'alerts-tab-rules' }, { id: 'maintenance', label: t('notifyTabQuiet'), tour: 'alerts-tab-maintenance' }, ...(can('alerts.write') ? [{ id: 'reports', label: t('notifyTabReports'), tour: 'alerts-tab-reports' }] : [])]} onChange={(id) => setParams({ tab: id === 'rules' ? null : id })} />
}

export interface Escalate { minutes: number; channels: string[] }
const WAITS = [5, 10, 15, 30, 60, 120, 240, 480]
export function EscalateFields({ value, onChange, channels }: { value: Escalate | null; onChange: (v: Escalate | null) => void; channels: { id: string; label: string; note: string }[] }) {
  return <><Switch label={t('notifyEscalate')} tip={t('notifyEscalateTip')} tour="rule-escalate" on={!!value} onChange={(on) => onChange(on ? { minutes: 15, channels: [] } : null)} />
    {value && <><Field label={t('notifyEscalateAfter')}>{(id) => <Select id={id} label={t('notifyEscalateAfter')} tour="rule-escalate-after" width="100%" value={String(value.minutes)} onChange={(x) => onChange({ ...value, minutes: Number(x) })} options={[...new Set([...WAITS, value.minutes])].sort((a, b) => a - b).map((x) => ({ value: String(x), label: x < 60 || x % 60 ? unit(x, 'minute') : unit(x / 60, 'hour') }))} />}</Field>
      <Checks label={t('notifyEscalateTo')} tour="rule-escalate-to" value={value.channels} onChange={(x) => onChange({ ...value, channels: x })} items={channels} /></>}</>
}

/** Birden çok servis; hiçbiri seçilmezse hepsi. */
export function ServicesField({ value, known, onChange, tour }: { value: string[]; known: string[]; onChange: (v: string[]) => void; tour: string }) {
  return <Field label={t('services')} tip={t('servicePrefixTip')}>{(id) => <div className="row wrap">{value.map((s) => <span key={s} className="tag chip">{s}<button type="button" aria-label={`${t('remove')}: ${s}`} onClick={() => onChange(value.filter((x) => x !== s))}><Icon n="close" s={12} /></button></span>)}<Select id={id} free label={t('addService')} tour={tour} value="" onChange={(s) => s && !value.includes(s) && onChange([...value, s])} options={[{ value: '', label: t(value.length ? 'addService' : 'allServices') }, ...known.filter((s) => !value.includes(s)).map((s) => ({ value: s, label: s }))]} /></div>}</Field>
}

export const myZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
export function ZoneField({ value, onChange, tour }: { value: string; onChange: (v: string) => void; tour: string }) {
  const all = (Intl as unknown as { supportedValuesOf?: (k: string) => string[] }).supportedValuesOf?.('timeZone') ?? []
  return <Field label={t('notifyZone')}>{(id) => <Select id={id} label={t('notifyZone')} tour={tour} width="100%" value={value} onChange={onChange} options={[...new Set([value, myZone(), 'UTC', ...all])].map((z) => ({ value: z, label: z.replace(/_/g, ' ') }))} />}</Field>
}

/** Haftanın günleri, pazartesiden başlar; 0 pazar. */
export const DAYS = [1, 2, 3, 4, 5, 6, 0]
export const dayName = (d: number, style: 'short' | 'long' = 'long') => new Intl.DateTimeFormat(document.documentElement.lang || 'en', { weekday: style, timeZone: 'UTC' }).format(new Date(Date.UTC(2026, 1, 1 + d)))
export function DayPicks({ value, onChange, tour }: { value: number[]; onChange: (v: number[]) => void; tour: string }) {
  return <div className="field"><div className="label">{t('notifyDays')}</div><div className="segments" role="group" aria-label={t('notifyDays')} data-tour={tour}>{DAYS.map((d) => <button type="button" key={d} aria-pressed={value.includes(d)} aria-label={dayName(d)} title={dayName(d)} onClick={() => onChange(value.includes(d) ? value.filter((x) => x !== d) : [...value, d])}>{dayName(d, 'short')}</button>)}</div></div>
}

export const hhmm = (m: number) => `${String(Math.floor(m / 60) % 24).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`
export const minutesOf = (s: string) => { const m = /^(\d\d?)[:.](\d\d)$/.exec(s.trim()); return m && +m[1] < 24 && +m[2] < 60 ? +m[1] * 60 + +m[2] : null }
export const ClockField = ({ label, value, onChange, tour, tip }: { label: string; value: string; onChange: (v: string) => void; tour: string; tip?: string }) => <Field label={label} tip={tip} error={value && minutesOf(value) === null ? t('notifyBadClock') : undefined}>{(id) => <input id={id} className="input mono" data-tour={tour} autoComplete="off" inputMode="numeric" maxLength={5} placeholder="09:00" aria-invalid={!!value && minutesOf(value) === null} value={value} onChange={(e) => onChange(e.target.value)} />}</Field>
export const daysText = (d: number[]) => (d.length === 7 ? t('notifyEveryDay') : DAYS.filter((x) => d.includes(x)).map((x) => dayName(x, d.length > 2 ? 'short' : 'long')).join(', '))
export const placeText = (project: string, services: string[]) => [project, services.join(', ')].filter(Boolean).join(': ')
export const via = (ids: string[], list?: { id: string; name: string }[]) => tf('notifyTo', { to: ids.map((id) => list?.find((c) => c.id === id)?.name).filter(Boolean).join(', ') || '–' })
