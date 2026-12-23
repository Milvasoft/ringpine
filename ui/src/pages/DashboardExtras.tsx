import { Fragment, useEffect, type ReactNode } from 'react'
import { t, type Key } from '../i18n'
import { setParams, useLocation } from '../lib'
import { Icon, Select } from '../ui'
import type { Widget } from './Dashboards'

const LINK = /\[([^\]\n]+)\]\((https?:\/\/[^\s)]+)\)|(https?:\/\/[^\s<>"]+[^\s<>".,;:!?)])|\*\*([^*\n]+)\*\*/g
function inline(s: string): ReactNode[] {
  const out: ReactNode[] = []
  let at = 0
  for (const m of s.matchAll(LINK)) { if (m.index > at) out.push(s.slice(at, m.index)); out.push(m[4] ? <b key={m.index}>{m[4]}</b> : <a key={m.index} className="link" href={m[2] ?? m[3]} target="_blank" rel="noopener noreferrer">{m[1] ?? m[3]}</a>); at = m.index + m[0].length }
  return [...out, s.slice(at)]
}
/** Panodaki yazı: başlık (#), madde (-), **kalın** ve bağlantı. HTML işlenmez, olduğu gibi yazı olarak görünür. */
export function TextBlock({ text }: { text: string }) {
  return <div className="boardtext">{text.replace(/\r/g, '').split(/\n{2,}/).map((p, i) => {
    const l = p.split('\n').filter(Boolean)
    if (l.length && l.every((x) => /^\s*[-*] /.test(x))) return <ul key={i}>{l.map((x, j) => <li key={j}>{inline(x.replace(/^\s*[-*] /, ''))}</li>)}</ul>
    if (/^#{1,3} /.test(l[0] ?? '')) return <Fragment key={i}><h3>{inline(l[0].replace(/^#+ /, ''))}</h3>{l.length > 1 && <p>{l.slice(1).map((x, j) => <Fragment key={j}>{j > 0 && <br />}{inline(x)}</Fragment>)}</p>}</Fragment>
    return <p key={i}>{l.map((x, j) => <Fragment key={j}>{j > 0 && <br />}{inline(x)}</Fragment>)}</p>
  })}</div>
}

/** Üstteki servis ve ortam seçimi, kendi servisi ya da ortamı yazılmamış grafiklere uygulanır. */
export const withPlace = (w: Widget, service: string, env: string): Widget => ({ ...w, measure: { ...w.measure, service: w.measure.service || service, env: w.measure.env || env } })

export const EVERY = ['30', '60', '300', '900']
/** Duvar ekranı: menü ve düğmeler gizlenir, pano kendiliğinden yenilenir. Adresteki full=1 ile bağlantı olarak da açılır. */
export function useFull() {
  const { params } = useLocation(), full = params.get('full') === '1', every = EVERY.includes(params.get('every') ?? '') ? params.get('every')! : '60'
  useEffect(() => {
    if (!full) return
    document.documentElement.dataset.full = ''
    const left = () => { if (!document.fullscreenElement) setParams({ full: null }, true) }, key = (e: KeyboardEvent) => { if (e.key === 'Escape' && !document.querySelector('.pop, [role=dialog]')) setParams({ full: null }, true) }
    document.addEventListener('fullscreenchange', left); document.addEventListener('keydown', key)
    return () => { delete document.documentElement.dataset.full; document.removeEventListener('fullscreenchange', left); document.removeEventListener('keydown', key); if (document.fullscreenElement) void document.exitFullscreen().catch(() => {}) }
  }, [full])
  return { full, every: Number(every) * 1000, open: () => { setParams({ full: '1' }); void document.documentElement.requestFullscreen?.().catch(() => {}) } }
}
export function FullBar() {
  const { params } = useLocation()
  return <><Select label={t('apmEvery')} tour="dashboard-every" icon="refresh" value={params.get('every') ?? '60'} onChange={(v) => setParams({ every: v === '60' ? null : v }, true)} options={EVERY.map((x) => ({ value: x, label: t(`apmEvery.${x}` as Key) }))} /><button className="btn icon" data-tour="dashboard-full-close" aria-label={t('apmFullClose')} title={t('apmFullClose')} onClick={() => setParams({ full: null }, true)}><Icon n="close" /></button></>
}
