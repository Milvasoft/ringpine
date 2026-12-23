import { ago, t, tOr, when } from '../i18n'
import { useApi } from '../lib'
import { send, useAct } from '../me'
import { Bar, Err, Icon } from '../ui'

interface Session { id: string; created: string; used: string; until: string; ip: string; agent: string; how: string; current: boolean }
/** Tarayıcı ve işletim sisteminin adı; tanınmazsa gönderilen metnin kendisi. */
const device = (ua: string) => {
  const b = /Edg\//.test(ua) ? 'Edge' : /OPR\//.test(ua) ? 'Opera' : /Firefox\//.test(ua) ? 'Firefox' : /Chrome\//.test(ua) ? 'Chrome' : /Safari\//.test(ua) ? 'Safari' : '', o = /Windows/.test(ua) ? 'Windows' : /Android/.test(ua) ? 'Android' : /iPhone|iPad/.test(ua) ? 'iOS' : /Mac OS/.test(ua) ? 'macOS' : /Linux/.test(ua) ? 'Linux' : ''
  return [b, o].filter(Boolean).join(', ') || ua.slice(0, 60) || t('unknownDevice')
}
/** Açık oturumlar: kişinin kendisi profilinde, yönetici kullanıcının formunda görür. */
export function Sessions({ path, title = false }: { path: string; title?: boolean }) {
  const r = useApi<Session[]>(path), act = useAct()
  return <div className={title ? 'field' : ''}>{title && <div className="label">{t('sessions')}</div>}<Bar on={r.loading} />{(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
    {r.data && !r.data.length && <p className="faint">{t('noSessions')}</p>}
    <div className={title ? 'sessions' : ''}>{r.data?.map((s) => <div key={s.id} className="item row"><Icon n="device" /><div className="grow any"><b title={s.agent}>{device(s.agent)}</b> {s.current && <span className="tag">{t('thisDevice')}</span>}<div className="faint">{[s.ip, tOr(`how.${s.how}`, s.how), `${t('created')}: ${when(s.created)}`].filter(Boolean).join(' · ')}</div></div><span className="soft nowrap" title={when(s.used)}>{ago(s.used)}</span>{!s.current && <button className="btn small" data-tour="session-close" data-tour-act="never" disabled={act.busy} aria-label={`${t('signOut')}: ${device(s.agent)}`} onClick={() => act.run(async () => { await send('DELETE', `${path}/${s.id}`); r.reload() })}>{t('signOut')}</button>}</div>)}</div></div>
}
