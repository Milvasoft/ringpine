import { clock, t, tOr } from '../i18n'
import type { Log } from '../lib'
import { InfoTip } from '../ui'

interface Step { t?: number; c?: string; l?: string; m?: string; d?: string }
/** Sentry istemcisinin gönderdiği, okunması için yapılmamış alanlar: özellikler listesinde yer kaplamaz, JSON sekmesinde durur. */
export const HIDDEN = new Set(['breadcrumbs', 'debug_ids'])
const read = (v?: string): Step[] => { if (!v) return []; try { const l = JSON.parse(v) as unknown; return Array.isArray(l) ? l.filter((x): x is Step => !!x && typeof x === 'object') : [] } catch { return [] } }

/** Hatadan önce olanlar: gezilen ekranlar, basılan yerler, atılan istekler. En yenisi en altta, hatanın hemen üstünde. */
export function Steps({ log }: { log: Log }) {
  const steps = read(log.attrs.breadcrumbs), end = Date.parse(log.ts)
  if (!steps.length) return null
  const before = (at: number) => { const s = Math.max(0, (end - at) / 1000); return s < 60 ? `-${s.toFixed(1)}s` : s < 3600 ? `-${Math.floor(s / 60)}m ${Math.floor(s % 60)}s` : clock(new Date(at).toISOString(), false) }
  return <section className="stack" style={{ gap: 8 }}><h2 className="row" style={{ gap: 6 }}><InfoTip text={t('crumbsTip')} />{t('crumbs')}</h2>
    <ol className="steps" data-tour="log-steps">{steps.map((s, i) => { const bad = s.l === 'error' || s.l === 'fatal', name = s.c ?? ''; return <li key={i} className={bad ? 'bad' : ''}><time title={s.t ? clock(new Date(s.t).toISOString()) : undefined}>{s.t ? before(s.t) : ''}</time><i aria-hidden="true" /><div><span className="tag">{tOr(`crumb.${name.split('.')[0]}`, name || t('crumb.other'))}</span> {[s.m, s.d].filter(Boolean).map((x, k) => <span key={k} className={k && s.m ? 'soft any' : 'any'}>{k > 0 && ' '}{x}</span>)}</div></li> })}</ol>
  </section>
}
/** Telefon ya da tarayıcı: "Samsung SM-S911B", "Android 15". */
export const device = (a: Record<string, string>): [string, string, string][] => ([
  ['device.model', t('device'), a['device.model'] ?? ''], ['os.name', t('deviceOs'), a['os.name'] ?? ''], ['browser.name', t('deviceBrowser'), a['browser.name'] ?? ''], ['user.id', t('deviceUser'), a['user.id'] ?? ''],
] as [string, string, string][]).filter((x) => x[2])
export const deviceText = (k: string, a: Record<string, string>) => [a[k], a[k === 'os.name' ? 'os.version' : k === 'browser.name' ? 'browser.version' : ''], k === 'device.model' && a['device.simulator'] === 'true' ? `(${t('simulator')})` : ''].filter(Boolean).join(' ')
