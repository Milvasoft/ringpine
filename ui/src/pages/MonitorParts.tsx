import { useEffect, type ReactNode } from 'react'
import { ago, percent, t, tErr, tf, unit, type Key } from '../i18n'
import { send, useAct } from '../me'
import { InfoTip, useToast } from '../ui'
import { CHECKS } from './MonitorNotice'

/** İşlerin, yoklamaların ve hedeflerin ortak parçaları. */
export interface Place { id: string; name: string; enabled: boolean; project: string; service: string; env: string; channels: string[]; tags?: string[]; mine: boolean }
export interface Site extends Place { kind: string; writeLog: boolean; target: { url: string; method: string; expect: string; contains: string; timeout: number; every: number; certDays: number; anyCert: boolean; headers: string; body: string; user: string; jsonPath: string; jsonValue: string; record: string; resolver: string }; state: string; last: string | null; ms: number | null; code: number | null; error: string | null; expires: string | null; checks: number | null; failed: number | null; avg: number | null; /** Son başarılı yoklama; bir günden eskiyse boş */ good: string | null }

export const RED = ['missing', 'failed', 'long', 'down']
export const State = ({ s }: { s: string }) => <span className={'tag ' + (RED.includes(s) ? 'new' : s === 'late' ? 'grew' : s === 'up' ? 'hostup' : '')}>{t(`mon.state.${s}` as Key)}</span>
export const Fact = ({ k, tip, children }: { k: string; tip?: string; children: ReactNode }) => <div><span className="faint row" style={{ gap: 4 }}>{tip && <InfoTip text={tip} />}{k}</span><b className="any">{children}</b></div>
export const span = (m: number) => (m > 0 && m % 1440 === 0 ? unit(m / 1440, 'day') : m > 0 && m % 60 === 0 ? unit(m / 60, 'hour') : unit(m, 'minute'))
export const every = (s: number) => (s < 60 ? tf('monEverySeconds', { n: s }) : tf('monEvery', { t: span(s / 60) }))
export const fine2 = (n: number) => String(Math.round(n * 1000) / 1000)
/** Yüzde 100 yalnızca hiç hata yokken yazar. */
export const share = (ok: number, all: number) => { const v = ok / Math.max(1, all); return v < 1 && v > 0.999 ? percent(Math.floor(v * 1e5) / 1e5, 3) : percent(v) }
/** Yoklamanın neye baktığı: "Ping example.com" */
export const what = (x: Site) => (x.kind === 'http' || x.kind === 'ws' ? x.target.url : `${CHECKS[x.kind] ?? x.kind}${x.target.record ? ` ${x.target.record}` : ''} ${x.target.url}`)
export const certLeft = (x: Site) => (x.expires ? Math.floor((Date.parse(x.expires) - Date.now()) / 86400e3) : null)
/** Sertifika uyarısı; süresi yeterliyse ya da uyarı kapalıysa boş. */
export const certNote = (x: Site) => { const left = certLeft(x); return left === null || x.target.certDays <= 0 || left >= x.target.certDays ? '' : left < 0 ? t('monCertOver') : tf('monCertLeft', { d: unit(left, 'day') }) }
export const checked = (x: Site) => (x.state === 'waiting' || !x.last ? t('monNotChecked') : tf('monChecked', { ago: ago(x.last) }))

export function Pause({ path, x, onChanged }: { path: string; x: Place; onChanged: () => void }) {
  const act = useAct(), toast = useToast()
  useEffect(() => { if (act.err) toast(tErr(act.err)) }, [act.err]) // eslint-disable-line
  return <button className="btn" data-tour="monitor-pause" disabled={act.busy} onClick={() => act.run(async () => { await send('PUT', `/${path}/${x.id}/enabled`, { enabled: !x.enabled }); onChanged() })}>{t(x.enabled ? 'monPause' : 'monResume')}</button>
}
