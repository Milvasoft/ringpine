import { fine, num, t, tf, tOr, unit, when } from '../i18n'
import { qs } from '../lib'
import { dur } from '../units'

interface Data { kind: string; rule: string; service: string; query: string; count: number; threshold: number; minutes: number; problem: string; detail: string; unit?: string; agg?: string; from?: string; to?: string }
type Shown = { title: string; text: string; code: string; to: string }
type Make = (d: Data, over: boolean, name: string, place: Record<string, string>) => Shown
const page = (tab: string, place: Record<string, string>) => '/monitors' + qs({ ...place, tab })
/** Yoklama türleri; ürün adları çevrilmez. */
export const CHECKS: Record<string, string> = { http: 'HTTP(S)', ws: 'WebSocket', tcp: 'TCP', ping: 'Ping', dns: 'DNS', postgres: 'PostgreSQL', mysql: 'MySQL, MariaDB', sqlserver: 'SQL Server', redis: 'Redis', mongodb: 'MongoDB', rabbitmq: 'RabbitMQ' }
/** Sunucu yoklama hatasını "kod: ayrıntı" biçiminde verir. */
export const checkError = (e: string) => { const i = e.indexOf(': '), k = i < 0 ? e : e.slice(0, i); return tOr(`mon.error.${k}`, e) + (i < 0 ? '' : e.slice(i)) }

/** İş, yoklama, hedef ve olağan dışılık bildirimlerinin okunur hali. */
const TEXT: Record<string, Make> = {
  heartbeat: (d, over, name, place) => ({ title: over ? name : tf(d.problem === 'failed' ? 'n.jobFailed' : d.problem === 'long' ? 'n.jobLong' : 'n.jobMissing', { name: d.rule }), text: over ? '' : d.problem === 'missing' && d.from ? tf('monExpected', { t: when(d.from) }) : d.problem === 'long' ? tf('n.jobLimit', { t: unit(d.minutes, 'minute') }) : d.count > 0 ? tf('monExit', { n: d.count }) : '', code: over ? '' : d.detail, to: page('heartbeats', place) }),
  uptime: (d, over, name, place) => ({ title: over ? name : tf('n.siteDown', { name: d.rule }), text: over ? '' : checkError(d.problem) + (d.problem === 'status' && d.threshold ? ` (${d.threshold})` : ''), code: d.detail, to: page('uptime', place) }),
  cert: (d, over, name, place) => ({ title: over ? name : tf('n.cert', { name: d.rule }), text: over ? '' : d.count < 0 ? t('monCertOver') : tf('monCertLeft', { d: unit(d.count, 'day') }), code: d.detail, to: page('uptime', place) }),
  slo: (d, over, name, place) => ({ title: over ? name : tf('n.slo', { name: d.rule }), text: over ? '' : tf(Number(d.detail) <= 0 ? 'n.sloOver' : 'n.sloText', { x: fine(d.count), h: unit(d.minutes / 60, 'hour'), left: num(d.detail) }), code: '', to: page('slos', place) }),
  anomaly: (d, over, name, place) => { const v = d.unit === 'ms' ? dur : num, q = [d.service && `service = ${JSON.stringify(d.service)}`, d.query && (d.service ? `(${d.query})` : d.query)].filter(Boolean).join(' and '); return { title: over ? name : tf('n.anomaly', { name: d.rule }), text: tf('n.anomalyText', { v: v(d.count), m: d.minutes, usual: v(d.threshold) }), code: '', to: d.unit === 'ms' ? '/services' + qs({ ...place, from: d.from, to: d.to }) : '/logs' + qs({ ...place, q, from: d.from, to: d.to }) } },
}
/** Silinen, durdurulan ya da uyarısı kapatılanın düzeldiği bilinmez; öyle de yazılmaz. */
export const MONITOR = Object.fromEntries(Object.entries(TEXT).map(([k, f]): [string, Make] => [k, (d, over, name, place) => f(d, over, over && d.agg === 'gone' ? tf('n.host.gone', { name: d.rule }) : name, place)]))
