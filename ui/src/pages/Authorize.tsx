import { useEffect, useState } from 'react'
import { ago, t, tf, when } from '../i18n'
import { useApi, type ApiError } from '../lib'
import { send, useAct, type AuthState } from '../me'
import { Bar, Confirm, Err, Icon, Segments } from '../ui'
import { Shell } from './LoginShell'

interface Asked { name: string; host: string; local: boolean }
/** Bir uygulama (Claude gibi) kişinin girişiyle bağlanmak istiyor; izin burada verilir. */
export function Authorize({ user, onSignOut }: { user: NonNullable<AuthState['user']>; onSignOut: () => void }) {
  const [body] = useState(() => { const p = new URLSearchParams(location.search), g = (k: string) => p.get(k); return { clientId: g('client_id'), redirectUri: g('redirect_uri'), responseType: g('response_type'), challenge: g('code_challenge'), method: g('code_challenge_method'), state: g('state'), resource: g('resource') } })
  const [app, setApp] = useState<Asked>(), [bad, setBad] = useState<ApiError>(), [access, setAccess] = useState('read'), [done, setDone] = useState(''), act = useAct()
  useEffect(() => { send<Asked>('POST', '/oauth/check', body).then(setApp, setBad) }, [body])
  const answer = (allow: boolean) => act.run(async () => { const r = await send<{ to: string }>('POST', '/oauth/answer', { ...body, access, allow }); setDone(t(allow ? 'appAllowed' : 'appRefused')); location.href = r.to })
  return (
    <Shell scope="app-form" onSubmit={(e) => { e.preventDefault(); if (app && !act.busy) answer(true) }}>
      {bad && <><h1>{t('appBadTitle')}</h1><Err e={bad} /><p className="soft">{t('appBadText')}</p></>}
      {!bad && !app && <Bar on />}
      {done ? <p className="note" role="status" data-tour-state="app-answered">{done}</p> : app && <>
        <h1>{tf('appAsk', { name: app.name })}</h1>
        <p className="soft">{app.local ? t('appLocal') : tf('appHost', { host: app.host })}</p>
        <Segments label={t('appAccess')} tour="app-access" value={access} onChange={setAccess} items={[{ id: 'read', label: t('appRead') }, { id: 'control', label: t('appControl') }]} />
        <p className={access === 'control' ? 'note warn' : 'note'} aria-live="polite">{t(access === 'control' ? 'appControlText' : 'appReadText')}</p>
        {act.err && <Err e={act.err} />}
        <div className="end"><button type="button" className="btn" data-tour="app-refuse" disabled={act.busy} onClick={() => answer(false)}>{t('appRefuse')}</button><button className="btn primary" data-tour="app-allow" data-tour-act="never" disabled={act.busy}>{t('appAllow')}</button></div>
      </>}
      {!done && <p className="faint">{tf('appSignedIn', { name: user.name || user.userName })} <button type="button" className="link plain" data-tour="app-other-user" onClick={onSignOut}>{t('signOut')}</button></p>}
    </Shell>
  )
}

interface App { id: string; name: string; host: string; access: string; created: string; used: string }
/** Profildeki liste: bağlı uygulamalar ve bağlantıyı kesme. */
export function ConnectedApps() {
  const r = useApi<App[]>('/me/apps'), act = useAct(), [del, setDel] = useState<App | null>(null)
  return <><Bar on={r.loading} />{(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
    {r.data && !r.data.length && <p className="faint">{t('appsNone')}</p>}
    {r.data?.map((a) => <div key={a.id} className="item row"><Icon n="connect" /><div className="grow any"><b>{a.name}</b> <span className="tag">{t(a.access === 'control' ? 'appControl' : 'appRead')}</span><div className="faint">{[a.host, `${t('created')}: ${when(a.created)}`].join(' · ')}</div></div><span className="soft nowrap" title={when(a.used)}>{ago(a.used)}</span><button className="btn small" data-tour="app-disconnect" data-tour-act="never" aria-haspopup="dialog" aria-label={`${t('appDisconnect')}: ${a.name}`} onClick={() => setDel(a)}>{t('appDisconnect')}</button></div>)}
    {del && <Confirm text={tf('appDisconnectAsk', { name: del.name })} yes={t('appDisconnect')} onYes={() => act.run(async () => { await send('DELETE', `/me/apps/${del.id}`); r.reload() })} onClose={() => setDel(null)} />}</>
}
