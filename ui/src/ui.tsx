import { createContext, useCallback, useContext, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { low, t, tErr, tf, type Key } from './i18n'
import { carry, copy, go, useProjects, type ApiError, type Level } from './lib'
import { useGlide, useLinger } from './motion'

const P: Record<string, string> = {
  logs: 'M4 6h16M4 12h16M4 18h10', patterns: 'M4 5h7v6H4zM13 5h7v6h-7zM4 13h7v6H4zM13 13h7v6h-7z', incident: 'M12 4 3 19h18zM12 10v4M12 16.8v.2', services: 'M4 5h16v5H4zM4 14h16v5H4zM7.5 7.5h.01M7.5 16.5h.01', deploys: 'M12 15V4M7.5 8.500 12 4l4.500 4.500M5 15v4h14v-4', fixes: 'M5 12.500l4.500 4.500L19 7.500', connect: 'M9 7V3M15 7V3M7 7h10v4a5 5 0 0 1-10 0zM12 16v5', system: 'M4 12h4l2-6 4 12 2-6h4',
  up: 'M7 14l5-5 5 5', pause: 'M9 6v12M15 6v12', play: 'M8 5.500l10 6.500-10 6.500z', globe: 'M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16zM4 12h16M12 4c5 5 5 11 0 16-5-5-5-11 0-16z', eye: 'M3 12s3.500-6 9-6 9 6 9 6-3.500 6-9 6-9-6-9-6zM12 9.500a2.500 2.500 0 1 0 0 5 2.500 2.500 0 0 0 0-5z', eyeoff: 'M4 4l16 16M9.900 6.200A9 9 0 0 1 12 6c5.500 0 9 6 9 6a16 16 0 0 1-2.700 3.300M6.300 8A15.500 15.500 0 0 0 3 12s3.500 6 9 6a9 9 0 0 0 3.800-.8', apps: 'M7 3h10a1 1 0 0 1 1 1v16a1 1 0 0 1-1 1H7a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1zM10.500 18h3', hosts: 'M7 3h10v18H7zM10 7h4M10 10.500h4M12 17h.01', traces: 'M4 6h9M8 12h9M12 18h8', dashboards: 'M4 5h7v8H4zM13 5h7v4h-7zM13 11h7v8h-7zM4 15h7v4H4z', projects: 'M4 7h6l2 2h8v10H4z', bookmark: 'M7 4h10v16l-5-4-5 4z', download: 'M12 4v11M7.5 10.500 12 15l4.500-4.500M5 19h14', mute: 'M6 16V11a6 6 0 0 1 9.500-4.900M18 11v5l1.500 2H8M10 20.500h4M4 4l16 16', clock: 'M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16zM12 8v4.500l3 2', disk: 'M5 7c0-1.700 3.100-3 7-3s7 1.300 7 3-3.100 3-7 3-7-1.300-7-3zM5 7v10c0 1.700 3.100 3 7 3s7-1.300 7-3V7M5 12c0 1.700 3.100 3 7 3s7-1.300 7-3', archive: 'M4 5h16v4H4zM6 9v10h12V9M10 13h4', edit: 'M5 19l.8-3.800L15.500 5.500l3 3-9.700 9.700zM13.500 7.500l3 3', left: 'M14 7l-5 5 5 5', drag: 'M9 6h.01M9 12h.01M9 18h.01M15 6h.01M15 12h.01M15 18h.01', dots: 'M6 12h.01M12 12h.01M18 12h.01', device: 'M4 5h16v11H4zM9 20h6',
  alerts: 'M6 16V11a6 6 0 0 1 12 0v5l1.500 2h-15zM10 20.500h4', bell: 'M6 16V11a6 6 0 0 1 12 0v5l1.500 2h-15zM10 20.500h4', settings: 'M4 7h9M17 7h3M4 17h3M11 17h9M15 5v4M9 15v4', gear: 'M4 7h9M17 7h3M4 17h3M11 17h9M15 5v4M9 15v4', user: 'M12 4a4 4 0 1 0 0 8 4 4 0 0 0 0-8zM5 20c.6-3.600 3.400-5.500 7-5.500s6.400 1.900 7 5.500', users: 'M9 5a3.500 3.500 0 1 0 0 7 3.500 3.500 0 0 0 0-7zM3 19c.4-3 2.700-4.500 6-4.500s5.600 1.500 6 4.500M15.500 5.300a3.500 3.500 0 0 1 0 6.400M17.500 14.800c2 .5 3.200 1.900 3.500 4.200', shield: 'M12 4l7 2.500v5c0 4.300-2.900 7.300-7 8.500-4.100-1.200-7-4.200-7-8.500v-5z', key: 'M8 11a4 4 0 1 0 0 8 4 4 0 0 0 0-8zM11 12.500 19.500 4M16 7.500l2.500 2.500', list: 'M8 6h12M8 12h12M8 18h12M4 6h.01M4 12h.01M4 18h.01', sun: 'M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8zM12 3v2M12 19v2M3 12h2M19 12h2M5.600 5.600 7 7M17 17l1.400 1.400M18.400 5.600 17 7M7 17l-1.400 1.400', moon: 'M19 14.500A7.500 7.500 0 0 1 9.500 5 7.500 7.500 0 1 0 19 14.500z',
  search: 'M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14zM16.200 16.200 20 20', close: 'M6 6l12 12M18 6 6 18', down: 'M7 10l5 5 5-5', right: 'M10 7l5 5-5 5', check: 'M5 12.500l4.500 4.500L19 7.500', copy: 'M9 9h10v10H9zM5 15V5h10', live: 'M8 6l10 6-10 6z', stop: 'M7 7h10v10H7z', refresh: 'M19 12a7 7 0 1 1-2.100-5M19 4v4h-4', plus: 'M12 5v14M5 12h14', minus: 'M5 12h14', exclude: 'M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16zM6.400 6.400l11.200 11.200', info: 'M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16zM12 11v5M12 8v.2', menu: 'M4 7h16M4 12h16M4 17h16', filter: 'M4 6h16l-6 7v5l-4 1.500V13z', out: 'M10 5H5v14h5M14 8l4 4-4 4M18 12H9', table: 'M4 5h16v14H4zM4 10h16M10 5v14', chart: 'M5 19V9M12 19V5M19 19v-7', trash: 'M5 7h14M9 7V4h6v3M7 7l1 13h8l1-13', map: 'M4 9h5v6H4zM15 4h5v6h-5zM15 14h5v6h-5zM9 11.5l6-4M9 12.5l6 4', metrics: 'M4 4v16h16M7.5 14l3.5-4 3 2.5L19 7', monitors: 'M12 19.500C7 16 4 13 4 9.500a4 4 0 0 1 8-1 4 4 0 0 1 8 1c0 3.500-3 6.500-8 10zM7.500 11.500h2l1.500-2.500 2 4 1.500-1.500h2', fit: 'M4 9V4h5M15 4h5v5M20 15v5h-5M9 20H4v-5', half: 'M12 4a8 8 0 1 0 0 16zM12 4a8 8 0 0 1 0 16', lang: 'M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16zM4 12h16M12 4c3 3 3 13 0 16M12 4c-3 3-3 13 0 16', spark: 'M12 4l1.800 5.200L19 11l-5.200 1.800L12 18l-1.800-5.200L5 11l5.200-1.800z',
}
export const Icon = ({ n, s = 16 }: { n: string; s?: number }) => <svg width={s} height={s} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={n === 'dots' ? 3 : 1.6} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={P[n]} /></svg>

export function Link({ to, children, ...rest }: { to: string; children: ReactNode; className?: string; 'data-tour'?: string; 'aria-current'?: 'page' | undefined; onClick?: () => void }) {
  return <a href={carry(to)} {...rest} onClick={(e) => { if (e.metaKey || e.ctrlKey || e.shiftKey || e.button) return; e.preventDefault(); rest.onClick?.(); go(to) }}>{children}</a>
}
/** Kaydın projesi; tek proje varken görünmez. */
export function ProjectTag({ id }: { id: string }) { const { all, many } = useProjects(), v = id || 'default'; return many ? <span className="tag" title={t('project')}>{all.find((p) => p.id === v)?.name ?? v}</span> : null }
export const Logo = () => <><img src="/symbol.svg" alt="" width={26} height={26} className="onlight" /><img src="/symbol-dark.svg" alt="" width={26} height={26} className="ondark" /></>
export const Lv = ({ l }: { l: Level }) => <span className={`lv ${l}`}><i />{l}</span>
export const Err = ({ e, retry }: { e: ApiError; retry?: () => void }) => <div className="note bad row" role="alert"><span className="grow">{tErr(e)}</span>{retry && <button className="btn small" onClick={retry}>{t('retry')}</button>}</div>
export const Bar = ({ on }: { on: boolean }) => <div className={'bar' + (on ? ' on' : '')} role="progressbar" aria-hidden={!on} aria-label={t('loading')} />
export const Empty = ({ title, text, children }: { title: string; text?: string; children?: ReactNode }) => <div className="empty"><b>{title}</b>{text && <p className="soft">{text}</p>}{children}</div>

export function InfoTip({ text }: { text: string }) {
  const [at, set] = useState<{ x: number; y: number } | null>(null)
  const show = (el: Element) => { const r = el.getBoundingClientRect(); set({ x: Math.max(8, Math.min(r.left - 8, innerWidth - 296)), y: r.bottom + 6 }) }
  return <span className="tip" tabIndex={0} role="note" aria-label={text} onMouseEnter={(e) => show(e.currentTarget)} onMouseLeave={() => set(null)} onFocus={(e) => show(e.currentTarget)} onBlur={() => set(null)}><Icon n="info" s={14} />{at && <span className="tipbox" style={{ left: at.x, top: at.y }}>{text}</span>}</span>
}
/** Sayfa başlığı: solda ad ve açıklaması, sağda düğmeler ve süzgeçler. */
export const Head = ({ title, tip, extra, children }: { title: ReactNode; tip?: string; extra?: ReactNode; children?: ReactNode }) => <div className="head"><div className="title"><h1 className="any">{title}</h1>{tip && <InfoTip text={tip} />}{extra}</div>{children}</div>
export function Field({ label, tip, error, children }: { label: string; tip?: string; error?: string; children: (id: string) => ReactNode }) {
  const id = useId()
  return <div className="field"><div className="label">{tip && <InfoTip text={tip} />}<label htmlFor={id}>{label}</label></div>{children(id)}{error && <span className="err" role="alert">{error}</span>}</div>
}

/** Dışarı tıklama ve Esc ile kapanan açılır alan. */
export function useDismiss(open: boolean, close: () => void) {
  const ref = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (!open) return
    const down = (e: MouseEvent) => { if (!ref.current?.contains(e.target as Node)) close() }
    const key = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.stopPropagation(); close() } }
    document.addEventListener('mousedown', down); document.addEventListener('keydown', key, true)
    return () => { document.removeEventListener('mousedown', down); document.removeEventListener('keydown', key, true) }
  }, [open, close])
  return ref
}

/** Seçenek çoksa üstünde arama kutusu çıkar. `free` verilirse listede olmayan değer de yazılabilir. */
export function Select({ value, options, onChange, label, tour, id, width, icon, up = false, free = false }: { icon?: string; up?: boolean; free?: boolean; value: string; options: { value: string; label: string; note?: string }[]; onChange: (v: string) => void; label: string; tour?: string; id?: string; width?: number | string }) {
  const [open, setOpen] = useState(false), [q, setQ] = useState('')
  const [on, setOn] = useState(0)
  const close = useCallback(() => setOpen(false), [])
  const ref = useDismiss(open, close)
  const list = useRef<HTMLDivElement>(null), button = useRef<HTMLButtonElement>(null)
  const find = free || options.length > 12, shown = q ? options.filter((o) => low(o.label + ' ' + (o.note ?? '')).includes(low(q))) : options, extra = free && q.trim() && !options.some((o) => o.value === q.trim()) ? q.trim() : ''
  const all = extra ? [...shown, { value: extra, label: tf('useTyped', { v: extra }), note: undefined }] : shown
  useEffect(() => { if (open) list.current?.querySelectorAll('[role=option]')[on]?.scrollIntoView({ block: 'nearest' }) }, [open, on])
  const pop = useLinger(open)
  const toggle = () => { setQ(''); setOn(Math.max(0, options.findIndex((o) => o.value === value))); setOpen(!open) }
  const choose = (v: string) => { onChange(v); close(); button.current?.focus() }
  const key = (e: React.KeyboardEvent) => {
    if (!open) { if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); toggle() } return }
    if (e.key === 'ArrowDown') { e.preventDefault(); setOn(Math.min(all.length - 1, on + 1)) } else if (e.key === 'ArrowUp') { e.preventDefault(); setOn(Math.max(0, on - 1)) } else if (e.key === 'Enter' || (e.key === ' ' && !find)) { e.preventDefault(); if (all[on]) choose(all[on].value) } else if (e.key === 'Tab') close()
  }
  const now = options.find((o) => o.value === value)?.label ?? (value || t('select'))
  return (
    <div className={'select' + (icon ? ' quiet' : '')} ref={ref} style={{ width }}>
      <button type="button" ref={button} id={id} className="btn" data-tour={tour} aria-haspopup="listbox" aria-expanded={open} aria-label={`${label}: ${now}`} onClick={toggle} onKeyDown={key}>{icon && <Icon n={icon} />}<span className="cut">{now}</span><Icon n="down" s={14} /></button>
      {pop.shown && <div className={'pop' + (up ? ' up' : '') + (pop.out ? ' out' : '')} inert={pop.out} ref={list}>
        {find && <input className="input popfind" type="search" autoFocus autoComplete="off" spellCheck={false} aria-label={t('search')} placeholder={t('search')} value={q} onChange={(e) => { setQ(e.target.value); setOn(0) }} onKeyDown={key} />}
        <div role="listbox" aria-label={label}>{all.map((o, i) => <button type="button" key={o.value} role="option" aria-selected={o.value === value} className={'opt' + (i === on ? ' on' : '')} tabIndex={-1} onMouseEnter={() => setOn(i)} onClick={() => choose(o.value)}><span className="cut">{o.label}</span>{o.note && <span className="faint">{o.note}</span>}{o.value === value && <span className="check"><Icon n="check" s={14} /></span>}</button>)}{!all.length && <p className="faint" style={{ padding: '6px 10px' }}>{t('none')}</p>}</div></div>}
    </div>
  )
}

export interface Item { label: string; note?: string; icon?: string; tour?: string; href?: string; danger?: boolean; on?: boolean; run?: () => void }
/** Düğmeye basınca açılan iş listesi. */
export function Menu({ label, icon, tour, items, className = 'btn', right = true, disabled, hide = false, children }: { label: string; icon?: string; tour?: string; items: (Item | null)[]; className?: string; right?: boolean; disabled?: boolean; hide?: boolean; children?: ReactNode }) {
  const [open, setOpen] = useState(false), close = useCallback(() => setOpen(false), []), ref = useDismiss(open, close), button = useRef<HTMLButtonElement>(null), pop = useLinger(open), [up, setUp] = useState(false)
  const show = () => { const r = button.current!.getBoundingClientRect(); setUp(innerHeight - r.bottom < 40 + 34 * items.length && r.top > innerHeight / 2); setOpen(true) }
  const move = (e: React.KeyboardEvent) => {
    const l = [...(ref.current?.querySelectorAll<HTMLElement>('.pop .opt') ?? [])], i = l.indexOf(document.activeElement as HTMLElement), d = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0
    if (d && l.length) { e.preventDefault(); if (!open) show(); else l[(i + d + l.length) % l.length].focus() } else if (e.key === 'Tab' && open) close()
  }
  useEffect(() => { if (open) ref.current?.querySelector<HTMLElement>('.pop .opt')?.focus() }, [open, ref])
  const done = (f?: () => void) => { close(); button.current?.focus(); f?.() }
  return (
    <div className="select" ref={ref} onKeyDown={move}>
      <button type="button" ref={button} className={className} data-tour={tour} disabled={disabled} aria-haspopup="menu" aria-expanded={open} aria-label={hide ? label : undefined} title={hide ? label : undefined} onClick={() => (open ? close() : show())}>{icon && <Icon n={icon} />}{!hide && <><span>{label}</span><Icon n="down" s={14} /></>}</button>
      {pop.shown && <div className={'pop' + (right ? ' right' : '') + (up ? ' up' : '') + (pop.out ? ' out' : '')} inert={pop.out} role="menu" aria-label={label}>{items.map((x, i) => !x ? <hr key={i} /> : x.href ? <a key={x.label} role="menuitem" className="opt" data-tour={x.tour} href={x.href} download onClick={() => done()}>{x.icon && <Icon n={x.icon} />}<span className="grow">{x.label}{x.note && <small>{x.note}</small>}</span></a> : <button type="button" key={x.label + i} role="menuitem" className={'opt' + (x.danger ? ' err' : '')} data-tour={x.tour} data-tour-act={x.danger ? 'never' : undefined} onClick={() => done(x.run)}>{x.icon && <Icon n={x.icon} />}<span className="grow">{x.label}{x.note && <small>{x.note}</small>}</span>{x.on && <Icon n="check" s={14} />}</button>)}{children}</div>}
    </div>
  )
}

function useModal(close: () => void) {
  const ref = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const before = document.activeElement as HTMLElement | null
    ;(ref.current?.querySelector<HTMLElement>('[data-autofocus]') ?? ref.current)?.focus()
    return () => before?.focus?.()
  }, [])
  const last = useRef(close); last.current = close
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      const all = document.querySelectorAll('[role=dialog]')
      if (all[all.length - 1] !== ref.current) return // yalnızca en üstteki pencere dinler
      if (e.key === 'Escape') last.current()
      if (e.key !== 'Tab') return
      const f = [...ref.current!.querySelectorAll<HTMLElement>('button:not(:disabled),a[href],input,textarea,[tabindex="0"]')]
      if (!f.length) return
      if (e.shiftKey && (document.activeElement === f[0] || document.activeElement === ref.current)) { e.preventDefault(); f[f.length - 1].focus() } else if (!e.shiftKey && document.activeElement === f[f.length - 1]) { e.preventDefault(); f[0].focus() }
    }
    document.addEventListener('keydown', key)
    return () => document.removeEventListener('keydown', key)
  }, [])
  return ref
}

/** Sağdan kayan panel; kapanışı da canlandırılır. Kaydedilmemiş yazı varsa önce sorar. */
export function Drawer({ title, onClose, dirty = false, wide = false, actions, footer, children }: { title: ReactNode; onClose: () => void; dirty?: boolean; wide?: boolean; actions?: ReactNode; footer?: (close: () => void) => ReactNode; children: ReactNode }) {
  const [out, setOut] = useState(false)
  const [ask, setAsk] = useState(false)
  const id = useId()
  const leave = () => setOut(true)
  const tryClose = () => (dirty ? setAsk(true) : leave())
  const ref = useModal(tryClose)
  // Tek satırlık alanda Enter, alttaki ana düğmeye basar
  const enter = (e: React.KeyboardEvent) => {
    const el = e.target as HTMLElement
    if (e.key !== 'Enter' || e.defaultPrevented || e.nativeEvent.isComposing || el.tagName !== 'INPUT' || el.closest('.pop')) return
    e.preventDefault(); ref.current?.querySelector<HTMLButtonElement>(':scope > footer .btn.primary, :scope > footer .btn.danger')?.click()
  }
  return (
    <>
      <div className={'veil' + (out ? ' out' : '')} onClick={tryClose} />
      <div className={'drawer' + (wide ? ' wide' : '') + (out ? ' out' : '')} onKeyDown={enter} role="dialog" aria-modal="true" aria-labelledby={id} tabIndex={-1} ref={ref} onAnimationEnd={(e) => { if (out && e.target === e.currentTarget) onClose() }}>
        <header><h2 id={id} className="grow">{title}</h2>{actions}<button className="btn ghost icon" aria-label={t('close')} onClick={tryClose}><Icon n="close" /></button></header>
        <div className="body">{children}</div>
        {footer && <footer>{footer(leave)}</footer>}
      </div>
      {ask && <Confirm text={t('unsaved')} yes={t('discard')} no={t('keepEditing')} onYes={leave} onClose={() => setAsk(false)} />}
    </>
  )
}
export function Confirm({ text, yes, no, onYes, onClose }: { text: string; yes: string; no?: string; onYes: () => void; onClose: () => void }) {
  const [out, setOut] = useState(false)
  const ref = useModal(() => setOut(true))
  return (
    <>
      <div className={'veil' + (out ? ' out' : '')} style={{ zIndex: 50 }} onClick={() => setOut(true)} />
      <div className={'dialog' + (out ? ' out' : '')} role="dialog" aria-modal="true" aria-label={text} tabIndex={-1} ref={ref} onAnimationEnd={(e) => { if (out && e.target === e.currentTarget) onClose() }}>
        <p>{text}</p><div className="row" style={{ justifyContent: 'flex-end' }}><button className="btn" data-autofocus onClick={() => setOut(true)}>{no ?? t('cancel')}</button><button className="btn danger" onClick={() => { onYes(); setOut(true) }}>{yes}</button></div>
      </div>
    </>
  )
}

const ToastCtx = createContext<(s: string) => void>(() => {})
export const useToast = () => useContext(ToastCtx)
export function Toasts({ children }: { children: ReactNode }) {
  const [m, set] = useState<{ s: string; n: number; out?: boolean } | null>(null)
  const show = useCallback((s: string) => set({ s, n: Date.now() }), [])
  useEffect(() => { if (!m) return; const x = setTimeout(() => set(m.out ? null : { ...m, out: true }), m.out ? 160 : 2600); return () => clearTimeout(x) }, [m])
  return <ToastCtx.Provider value={show}>{children}{m && <div className={'toast' + (m.out ? ' out' : '')} role="status" key={m.n}>{m.s}</div>}</ToastCtx.Provider>
}
export function Code({ text, tour }: { text: string; tour?: string }) {
  const toast = useToast(), [done, setDone] = useState(false)
  useEffect(() => { if (!done) return; const x = setTimeout(() => setDone(false), 1600); return () => clearTimeout(x) }, [done])
  return <div className="codewrap"><div className="codebox" tabIndex={0}><pre>{text}</pre></div><button className="btn small icon" data-tour={tour} aria-label={t('copy')} onClick={() => copy(text).then(() => { setDone(true); toast(t('copied')) })}><span className="glyphs" aria-hidden="true"><i data-current={!done}><Icon n="copy" s={14} /></i><i data-current={done}><Icon n="check" s={14} /></i></span></button></div>
}
export function Tabs({ value, items, onChange }: { value: string; items: { id: string; label: string; note?: string; tour?: string }[]; onChange: (id: string) => void }) {
  const ref = useGlide<HTMLDivElement>()
  return <div className="tabs" role="tablist" ref={ref}>{items.map((i) => <button key={i.id} role="tab" aria-selected={i.id === value} data-tour={i.tour} onClick={() => onChange(i.id)}>{i.label}{i.note && <small>{i.note}</small>}</button>)}</div>
}
/** Evet/hayır ayarı: satırın tamamı tıklanır. */
export const Switch = ({ label, tip, on, onChange, tour, disabled }: { label: string; tip?: string; on: boolean; onChange: (v: boolean) => void; tour?: string; disabled?: boolean }) => <div className="switchrow">{tip && <InfoTip text={tip} />}<button type="button" role="switch" className="switch wide" aria-checked={on} data-tour={tour} disabled={disabled} onClick={() => onChange(!on)}><span className="grow">{label}</span><i /></button></div>
/** Çoklu seçim listesi. */
export function Checks({ label, tip, tour, value, items, onChange }: { label: string; tip?: string; tour?: string; value: string[]; items: { id: string; label: string; note?: string; disabled?: boolean }[]; onChange: (v: string[]) => void }) {
  return <div className="field" role="group" aria-label={label} data-tour={tour}><div className="label">{tip && <InfoTip text={tip} />}{label}</div><div className="checks">{items.map((i) => { const on = value.includes(i.id); return <button type="button" key={i.id} role="checkbox" aria-checked={on} disabled={i.disabled} onClick={() => onChange(on ? value.filter((x) => x !== i.id) : [...value, i.id])}><span className="tick">{on && <Icon n="check" s={12} />}</span><span className="grow">{i.label}{i.note && <small>{i.note}</small>}</span></button> })}</div></div>
}
/** Az seçenekli, tek tıkla değişen seçim. */
export function Segments({ label, tour, value, items, onChange }: { label: string; tour?: string; value: string; items: { id: string; label: string; icon?: string; name?: string }[]; onChange: (id: string) => void }) {
  const ref = useGlide<HTMLDivElement>()
  return <div className="segments" ref={ref} role="group" aria-label={label} data-tour={tour}>{items.map((i) => <button type="button" key={i.id} aria-pressed={i.id === value} aria-label={i.name ?? (i.icon && i.label)} title={i.name ?? (i.icon && i.label)} onClick={() => onChange(i.id)}>{i.icon ? <Icon n={i.icon} /> : i.label}</button>)}</div>
}
export const levelOptions = () => (['trace', 'debug', 'info', 'warn', 'error'] as const).map((l) => ({ value: l, label: t('andUp').replace('{l}', l) }))
export const key = (k: string) => k as Key
