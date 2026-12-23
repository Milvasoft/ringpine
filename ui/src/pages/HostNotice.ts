import { num, percent, t, tf, unit, type Key } from '../i18n'
import { qs } from '../lib'

interface Data { count: number; threshold: number; minutes: number; host?: string; detail: string; metric?: string; agg?: string; project?: string }
/** Makine uyarısının zildeki hali. */
export function hostNotice(d: Data, over: boolean, place: Record<string, string>) {
  const what = d.metric ?? 'down', p = percent(d.count / 100), limit = tf('n.hostLimit', { x: percent(d.threshold / 100) }), box = what === 'container'
  const k = over && d.agg === 'gone' ? 'n.host.gone' : over ? `n.host.${what}.ok` : box ? (d.agg === 'restarting' ? 'n.host.restarting' : 'n.host.stopped') : `n.host.${what}`
  return { title: tf(k as Key, { host: d.host ?? '', p, name: box ? d.detail : (d.host ?? '') }), text: box ? `${t('n.host')} ${d.host}` : over ? '' : what === 'down' ? tf('n.hostLast', { t: unit(Math.max(1, d.count), 'minute') }) : what === 'disk' ? `${d.detail} · ${limit}` : `${tf('n.hostAverage', { m: num(d.minutes) })} · ${limit}`, code: '', to: `/hosts/${encodeURIComponent(d.host ?? '')}` + qs({ ...place, container: box ? d.detail : '' }) }
}
