import { createContext, useContext, useCallback, useRef, useState } from 'react'
import { ago, LANGS, num, setLang, t, tf, useLang, when, type Lang } from './i18n'
import { api, go, qs, useApi, type ApiError } from './lib'
import { withUnit } from './units'
import { roleName, send, useAct, useMe } from './me'
import { NoticeAck, type Ack } from './pages/NoticeAck'
import { hostNotice } from './pages/HostNotice'
import { MONITOR } from './pages/MonitorNotice'
import { Bar, Confirm, Drawer, Empty, Err, Icon, Link, ProjectTag, Segments, useDismiss } from './ui'

export interface Notice {
  id: string; ts: string; rule: string; kind: 'alert' | 'system'; status: 'firing' | 'resolved' | 'event'; fresh?: boolean; waits?: boolean; ack?: Ack | null
  data: { project?: string; metric?: string; agg?: string; unit?: string; rule: string; kind: string; service: string; env: string; query: string; count: number; threshold: number; minutes: number; patterns?: { id: string; template: string; count: number; version: string; exceptionType: string }[]; sample: string; problem: string; host: string; detail: string; from?: string; to?: string; channels?: string[]; silenced?: string; ackWithin?: number; ai?: string }
}
export const ruleName = (r: { id: string; name: string }) => (r.id === 'new-errors' && r.name === 'New errors' ? t('rule.newErrors') : r.id === 'server' && r.name === 'Log server trouble' ? t('rule.server') : r.name)

/** Bildirimin okunur hali: başlık, ayrıntı ve gidilecek sayfa. Bağlantı bildirimin kendi projesinde açılır. */
function describe(n: Notice): { title: string; text: string; code: string; to: string } {
  const d = n.data, where = d.service + (d.env ? ` (${d.env})` : ''), over = n.status === 'resolved', p = d.patterns ?? [], place = { in: d.project === '*' ? '*' : d.project || 'default' }
  const line = p[0] ? (p[0].exceptionType ? p[0].exceptionType + ': ' : '') + p[0].template : '', name = (over ? t('n.over') + ' ' : '') + ruleName({ id: n.rule, name: d.rule })
  switch (d.kind) {
    case 'new_error': return { title: p.length === 1 ? tf('n.newOne', { where }) : tf('n.newMany', { where, n: p.length }), code: line, text: '', to: p.length === 1 ? `/patterns/${p[0].id}` + qs(place) : '/incident' + qs({ ...place, service: d.service, env: d.env, from: d.from, to: d.to }) }
    case 'regressed': return { title: tf('n.regressed', { where }), code: line, text: '', to: p[0] ? `/patterns/${p[0].id}` + qs(place) : '/patterns' }
    case 'assigned': return { title: tf('n.assigned', { who: d.detail, where }), code: line, text: '', to: p.length === 1 ? `/patterns/${p[0].id}` + qs(place) : '/patterns' + qs({ ...place, state: 'mine' }) }
    case 'mentioned': return { title: tf('n.mentioned', { who: d.detail, where }), code: d.sample, text: line, to: p[0] ? `/patterns/${p[0].id}` + qs(place) : '/patterns' }
    case 'above': case 'below': return { title: name, text: tf(d.kind === 'above' ? 'n.above' : 'n.below', { n: num(d.count), m: d.minutes, x: num(d.threshold) }), code: over ? '' : d.sample, to: '/logs' + qs({ ...place, q: d.service ? `service = ${JSON.stringify(d.service)}` + (d.query ? ` and (${d.query})` : '') : d.query, from: d.from, to: d.to }) }
    case 'metric_above': case 'metric_below': { const v = (x: number) => withUnit(x, { source: d.metric ? 'metric' : 'duration' }, d.unit ?? ''); return { title: name, text: tf('n.metric', { what: d.metric || `${t('duration')} ${d.agg}`, v: v(d.count), m: d.minutes, x: v(d.threshold) }), code: '', to: '/services' + qs({ ...place, from: d.from, to: d.to }) } }
  }
  if (d.kind === 'host') return hostNotice(d, over, place)
  if (d.kind in MONITOR) return MONITOR[d.kind](d, over, name, place)
  const host = d.host ? `${t('n.host')} ${d.host}` : ''
  switch (d.problem) {
    case 'database': return { title: t(over ? 'n.dbUp' : 'n.dbDown'), text: host, code: over ? '' : d.detail, to: '/system' }
    case 'queue': return { title: t(over ? 'n.queueOk' : 'n.queue'), text: host, code: over ? '' : d.detail, to: '/system' }
    case 'disk': return { title: over ? t('n.diskOk') : tf('n.disk', { p: d.detail }), text: host, code: '', to: '/settings/retention' }
    case 'replica': return { title: t(over ? 'n.replicaOk' : 'n.replica'), text: over ? '' : d.detail, code: '', to: '/system' }
    case 'backup': return { title: t('n.backup'), text: host, code: d.detail, to: '/settings/backups' }
    case 'quota': return { title: tf('n.quota', { key: d.detail }), text: tf(d.query === 'day' ? 'n.quotaDay' : 'n.quotaMinute', { x: num(d.threshold) }), code: '', to: '/connect?tab=keys' }
    case 'code_account': case 'code_token': return { title: tf(d.problem === 'code_token' ? 'n.codeToken' : 'n.codeAccount', { x: d.detail }), text: '', code: '', to: '/settings/code' }
    case 'rejected': return { title: t('n.rejected'), text: host, code: d.detail, to: '/system' }
    default: return { title: `${t('n.channel')} ${d.rule}`, text: host, code: d.detail, to: '/settings/channels' }
  }
}
export function NoticeLine({ n, fresh = false, onGo }: { n: Notice; fresh?: boolean; onGo?: () => void }) {
  const x = describe(n), tone = n.status === 'resolved' ? '' : /above|below|assigned|mentioned|cert|anomaly/.test(n.data.kind) || (n.data.kind === 'host' && n.data.metric !== 'down') || ['channel', 'disk', 'quota', 'replica', 'slow', 'code_token'].includes(n.data.problem) ? 'warn' : 'error'
  return <>
    <Link to={x.to} className={'notice' + (fresh ? ' fresh' : '')} onClick={onGo}>
      <i className={'dot ' + tone} aria-hidden="true" />
      <span className="grow stack" style={{ gap: 2 }}><b className="any">{x.title}{fresh && <span className="vh"> ({t('unread')})</span>}</b>{!!n.data.project && n.data.project !== '*' && <span><ProjectTag id={n.data.project} /></span>}{x.text && <span className="soft">{x.text}</span>}{x.code && <span className="tmpl soft clamp">{x.code}</span>}{n.data.ai && <span className="soft">AI: {n.data.ai}</span>}{!!n.data.channels?.length && <span className="faint">{t('sentTo')} {n.data.channels.join(', ')}</span>}</span>
      <time className="faint nowrap" dateTime={n.ts} title={when(n.ts)}>{ago(n.ts)}</time>
    </Link>
    <NoticeAck n={n} />
  </>
}

/** Sayfa sayfa yüklenen bildirim listesi. */
/** @param mine Zil: kişinin sildikleri gelmez, okumadıkları işaretlidir. */
export function useNotices(mine = false) {
  const r = useApi<Notice[]>('/notices' + qs({ limit: 50, mine: mine ? 'true' : undefined })), [older, setOlder] = useState<Notice[]>([]), [end, setEnd] = useState(false), [busy, setBusy] = useState(false), [err, setErr] = useState<ApiError>()
  const all = [...(r.data ?? []), ...older]
  const more = async () => { setBusy(true); setErr(undefined); try { const x = await api<Notice[]>('/notices' + qs({ limit: 50, mine: mine ? 'true' : undefined, before: all.at(-1)!.ts })); setOlder([...older, ...x]); setEnd(x.length < 50) } catch (e) { setErr(e as ApiError) } finally { setBusy(false) } }
  const reset = () => { setOlder([]); setEnd(false); r.reload() }
  return { r, all, reset, more: !end && (r.data?.length ?? 0) >= 50 ? more : null, busy, err }
}

// Üst çubukta ve yan menüde birer zil var; sayı ve panel ortaktır
const BellCtx = createContext<{ n: number; open: boolean; show: () => void } | null>(null)
export function BellHost({ on, children }: { on: boolean; children: React.ReactNode }) {
  const u = useApi<{ count: number }>(on ? '/notices/unread' : null, 30_000), [open, setOpen] = useState(false)
  return (
    <BellCtx.Provider value={on ? { n: u.data?.count ?? 0, open, show: () => setOpen(true) } : null}>
      {children}
      {open && <BellPanel unread={u.data?.count ?? 0} onRead={u.reload} onClose={() => setOpen(false)} />}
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
function BellPanel({ unread, onRead, onClose }: { unread: number; onRead: () => void; onClose: () => void }) {
  const list = useNotices(true), shut = useRef<() => void>(null), act = useAct(), [ask, setAsk] = useState(false)
  const { r, all, reset, more, busy, err } = list
  // Yalnızca ekrandaki en yeniye kadar: o sırada gelen bildirim görülmeden kaybolmaz
  const change = (method: 'POST' | 'DELETE', path: string) => act.run(async () => { await send(method, path + qs({ until: all[0].ts })); reset(); onRead() })
  const open = (n: Notice) => { if (n.fresh) send('POST', `/notices/${n.id}/read`).then(onRead, () => {}); shut.current?.() }
  return (
    <Drawer title={t('bell')} onClose={onClose} footer={(close) => { shut.current = close; return <button className="btn" onClick={() => { close(); go('/alerts') }}>{t('alertRules')}</button> }}>
      <Bar on={r.loading} />{(r.error ?? err ?? act.err) && <Err e={(r.error ?? err ?? act.err)!} retry={r.reload} />}
      {all.length > 0 && <div className="row wrap"><button className="btn" data-tour="bell-read-all" disabled={act.busy || (!unread && !all.some((n) => n.fresh))} onClick={() => change('POST', '/notices/read')}><Icon n="check" />{t('bellReadAll')}</button><button className="btn" data-tour="bell-clear" data-tour-act="never" disabled={act.busy} onClick={() => setAsk(true)}><Icon n="trash" />{t('bellClear')}</button></div>}
      {r.data && (all.length ? <div className="notices">{all.map((n) => <NoticeLine key={n.id} n={n} fresh={n.fresh} onGo={() => open(n)} />)}</div> : <Empty title={t('noNotices')} text={t('noNoticesText')} />)}
      {more && <button className="btn" disabled={busy} onClick={more}>{t('more')}</button>}
      {ask && <Confirm text={t('bellClearAsk')} yes={t('bellClear')} onYes={() => change('DELETE', '/notices')} onClose={() => setAsk(false)} />}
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
        <Segments label={t('language')} tour="nav-language" value={lang} onChange={(v) => { setLang(v as Lang).catch(() => {}) }} items={LANGS.map((l) => ({ id: l.id, label: l.short, name: l.name }))} />
        <button className="opt" data-tour="nav-sign-out" onClick={onSignOut}><Icon n="out" />{t('signOut')}</button>
      </div>}
    </div>
  )
}
