import { createContext, useContext, useCallback, useEffect, useRef, useState } from 'react'
import { ago, num, setLang, t, tf, useLang, when } from './i18n'
import { api, go, qs, useApi, type ApiError } from './lib'
import { roleName, send, useMe } from './me'
import { Bar, Drawer, Empty, Err, Icon, Link, Segments, useDismiss } from './ui'

export interface Notice {
  id: string; ts: string; rule: string; kind: 'alert' | 'system'; status: 'firing' | 'resolved' | 'event'
  data: { rule: string; kind: string; service: string; env: string; query: string; count: number; threshold: number; minutes: number; patterns?: { id: string; template: string; count: number; version: string; exceptionType: string }[]; sample: string; problem: string; host: string; detail: string; from?: string; to?: string; channels?: string[] }
}
export const ruleName = (r: { id: string; name: string }) => (r.id === 'new-errors' && r.name === 'New errors' ? t('rule.newErrors') : r.id === 'server' && r.name === 'Log server trouble' ? t('rule.server') : r.name)

/** Bildirimin okunur hali: başlık, ayrıntı ve gidilecek sayfa. */
function describe(n: Notice) {
  const d = n.data, where = d.service + (d.env ? ` (${d.env})` : ''), over = n.status === 'resolved', p = d.patterns ?? []
  if (d.kind === 'new_error') return { title: p.length === 1 ? tf('n.newOne', { where }) : tf('n.newMany', { where, n: p.length }), code: p[0] && (p[0].exceptionType ? p[0].exceptionType + ': ' : '') + p[0].template, text: '', to: p.length === 1 ? `/patterns/${p[0].id}` : '/incident' + qs({ service: d.service, env: d.env, from: d.from, to: d.to }) }
  if (d.kind === 'above' || d.kind === 'below') return { title: (over ? t('n.over') + ' ' : '') + ruleName({ id: n.rule, name: d.rule }), text: tf(d.kind === 'above' ? 'n.above' : 'n.below', { n: num(d.count), m: d.minutes, x: num(d.threshold) }), code: over ? '' : d.sample, to: '/logs' + qs({ q: d.query, from: d.from, to: d.to }) }
  const title = d.problem === 'database' ? t(over ? 'n.dbUp' : 'n.dbDown') : d.problem === 'queue' ? t(over ? 'n.queueOk' : 'n.queue') : d.problem === 'rejected' ? t('n.rejected') : `${t('n.channel')} ${d.rule}`
  return { title, text: d.host ? `${t('n.host')} ${d.host}` : '', code: over ? '' : d.detail, to: d.problem === 'channel' ? '/settings/channels' : '/system' }
}
export function NoticeLine({ n, fresh = false, onGo }: { n: Notice; fresh?: boolean; onGo?: () => void }) {
  const x = describe(n), tone = n.status === 'resolved' ? '' : n.data.kind === 'above' || n.data.kind === 'below' || n.data.problem === 'channel' ? 'warn' : 'error'
  return (
    <Link to={x.to} className={'notice' + (fresh ? ' fresh' : '')} onClick={onGo}>
      <i className={'dot ' + tone} aria-hidden="true" />
      <span className="grow stack" style={{ gap: 2 }}><b className="any">{x.title}{fresh && <span className="vh"> ({t('unread')})</span>}</b>{x.text && <span className="soft">{x.text}</span>}{x.code && <span className="tmpl soft clamp">{x.code}</span>}{!!n.data.channels?.length && <span className="faint">{t('sentTo')} {n.data.channels.join(', ')}</span>}</span>
      <time className="faint nowrap" dateTime={n.ts} title={when(n.ts)}>{ago(n.ts)}</time>
    </Link>
  )
}

/** Sayfa sayfa yüklenen bildirim listesi. */
export function useNotices() {
  const r = useApi<Notice[]>('/notices?limit=50'), [older, setOlder] = useState<Notice[]>([]), [end, setEnd] = useState(false), [busy, setBusy] = useState(false), [err, setErr] = useState<ApiError>()
  const all = [...(r.data ?? []), ...older]
  const more = async () => { setBusy(true); setErr(undefined); try { const x = await api<Notice[]>('/notices' + qs({ limit: 50, before: all.at(-1)!.ts })); setOlder([...older, ...x]); setEnd(x.length < 50) } catch (e) { setErr(e as ApiError) } finally { setBusy(false) } }
  return { r, all, more: !end && (r.data?.length ?? 0) >= 50 ? more : null, busy, err }
}

// Üst çubukta ve yan menüde birer zil var; sayı ve panel ortaktır
const BellCtx = createContext<{ n: number; open: boolean; show: () => void } | null>(null)
export function BellHost({ on, children }: { on: boolean; children: React.ReactNode }) {
  const u = useApi<{ count: number; since: string }>(on ? '/notices/unread' : null, 30_000), [open, setOpen] = useState<string | null>(null)
  return (
    <BellCtx.Provider value={on ? { n: u.data?.count ?? 0, open: open !== null, show: () => setOpen(u.data?.since ?? '') } : null}>
      {children}
      {open !== null && <BellPanel since={open} onRead={u.reload} onClose={() => setOpen(null)} />}
    </BellCtx.Provider>
  )
}
export function Bell({ className }: { className: string }) {
  const b = useContext(BellCtx)
  if (!b) return null
  const { n } = b
  return (
    <button className={className} data-tour="nav-bell" aria-haspopup="dialog" aria-expanded={b.open} aria-label={n ? `${t('bell')}, ${tf('unreadN', { n })}` : t('bell')} onClick={b.show}><Icon n="bell" /><span className="label-s">{t('bell')}</span>{n > 0 && <span className="count" aria-hidden="true">{n > 99 ? '99+' : n}</span>}</button>
  )
}
function BellPanel({ since, onRead, onClose }: { since: string; onRead: () => void; onClose: () => void }) {
  const { r, all, more, busy, err } = useNotices(), shut = useRef<() => void>(null)
  // Liste ekrana geldikten sonra okundu sayılır
  const shown = !!r.data
  useEffect(() => { if (shown) send('POST', '/notices/read').then(onRead, () => {}) }, [shown, onRead])
  return (
    <Drawer title={t('bell')} onClose={onClose} footer={(close) => { shut.current = close; return <button className="btn" onClick={() => { close(); go('/alerts') }}>{t('alertRules')}</button> }}>
      <Bar on={r.loading} />{(r.error ?? err) && <Err e={(r.error ?? err)!} retry={r.reload} />}
      {r.data && (all.length ? <div className="notices">{all.map((n) => <NoticeLine key={n.id} n={n} fresh={n.status !== 'resolved' && n.ts > since} onGo={() => shut.current?.()} />)}</div> : <Empty title={t('noNotices')} text={t('noNoticesText')} />)}
      {more && <button className="btn" disabled={busy} onClick={more}>{t('more')}</button>}
    </Drawer>
  )
}

export function AccountMenu({ theme, setTheme, onSignOut }: { theme: 'auto' | 'light' | 'dark'; setTheme: (v: 'auto' | 'light' | 'dark') => void; onSignOut: () => void }) {
  const { me } = useMe(), lang = useLang(), [open, setOpen] = useState(false), close = useCallback(() => setOpen(false), []), ref = useDismiss(open, close)
  return (
    <div className="account" ref={ref}>
      <button className="nav quiet" data-tour="nav-account" aria-haspopup="menu" aria-expanded={open} onClick={() => setOpen(!open)}><Icon n="user" /><span className="cut grow" style={{ textAlign: 'left' }}>{me.name}</span><Icon n="down" s={14} /></button>
      {open && <div className="pop up stack" role="group" aria-label={me.name} style={{ gap: 4 }}>
        <div className="who"><b className="any">{me.name}</b><span className="faint any">{me.roles.map(roleName).join(', ')}</span></div>
        <Link to="/profile" className="opt" data-tour="nav-profile" onClick={close}><Icon n="user" />{t('profile')}</Link>
        <Segments label={t('theme')} tour="nav-theme" value={theme} onChange={(v) => setTheme(v as typeof theme)} items={[{ id: 'auto', label: t('auto'), icon: 'half' }, { id: 'light', label: t('light'), icon: 'sun' }, { id: 'dark', label: t('dark'), icon: 'moon' }]} />
        <Segments label={t('language')} tour="nav-language" value={lang} onChange={(v) => setLang(v as 'en' | 'tr')} items={[{ id: 'en', label: 'English' }, { id: 'tr', label: 'Türkçe' }]} />
        <button className="opt" data-tour="nav-sign-out" onClick={onSignOut}><Icon n="out" />{t('signOut')}</button>
      </div>}
    </div>
  )
}
