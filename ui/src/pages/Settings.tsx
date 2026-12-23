import { useEffect, useState } from 'react'
import { LANGS, t, tf, tOr, when, type Key } from '../i18n'
import { api, qs, setParams, useApi, useLocation, type ApiError } from '../lib'
import { send, useAct, useCan } from '../me'
import { Bar, Empty, Err, Field, Head, Icon, Link, Select, Switch, useToast } from '../ui'
import { Backups, Projects, Purges, Retention } from './Storage'
import { Channels } from './Channels'
import { Sso } from './Sso'
import { Roles, Users } from './Users'

const PAGES: { id: string; k: Key; perm: string; icon: string; view: () => React.ReactNode }[] = [
  { id: 'general', k: 'general', perm: 'settings.manage', icon: 'gear', view: () => <General /> },
  { id: 'users', k: 'users', perm: 'users.manage', icon: 'users', view: () => <Users /> },
  { id: 'roles', k: 'roles', perm: 'users.manage', icon: 'shield', view: () => <Roles /> },
  { id: 'sso', k: 'sso', perm: 'users.manage', icon: 'key', view: () => <Sso /> },
  { id: 'channels', k: 'channels', perm: 'settings.manage', icon: 'bell', view: () => <Channels /> },
  { id: 'projects', k: 'projects', perm: 'projects.manage', icon: 'projects', view: () => <Projects /> },
  { id: 'retention', k: 'retentionPage', perm: 'settings.manage', icon: 'clock', view: () => <Retention /> },
  { id: 'delete-logs', k: 'deleteLogs', perm: 'logs.delete', icon: 'trash', view: () => <Purges /> },
  { id: 'backups', k: 'backups', perm: 'settings.manage', icon: 'archive', view: () => <Backups /> },
  { id: 'activity', k: 'activity', perm: 'activity.read', icon: 'list', view: () => <Activity /> },
]
export const settingsPerms = PAGES.map((p) => p.perm)

export function Settings({ id }: { id: string }) {
  const can = useCan(), pages = PAGES.filter((p) => can(p.perm)), page = pages.find((p) => p.id === id) ?? (id ? undefined : pages[0])
  return (
    <div className="page settings">
      <nav className="subnav" aria-label={t('settings')}><h2>{t('settings')}</h2>{pages.map((p) => <Link key={p.id} to={`/settings/${p.id}`} className="nav" data-tour={`settings-${p.id}`} aria-current={p === page ? 'page' : undefined}><Icon n={p.icon} />{t(p.k)}</Link>)}</nav>
      <div className="col">{page ? page.view() : <div className="card"><Empty title={t('err.forbidden')} text={t('forbiddenText')} /></div>}</div>
    </div>
  )
}

interface G { publicUrl: string; passwordLogin: boolean; language: string; detected: string; encrypts: boolean }
function General() {
  const r = useApi<G>('/settings/general'), can = useCan(), toast = useToast(), act = useAct(), [v, setV] = useState<G>()
  useEffect(() => { if (r.data) setV(r.data) }, [r.data])
  const same = v && r.data && v.publicUrl === r.data.publicUrl && v.passwordLogin === r.data.passwordLogin && v.language === r.data.language
  const save = () => act.run(async () => { await send('PUT', '/settings/general', { publicUrl: v!.publicUrl, passwordLogin: v!.passwordLogin, language: v!.language }); toast(t('saved')); r.reload() })
  return <>
    <Head title={t('general')}><button className="btn primary" data-tour="general-save" disabled={act.busy || !v || !!same} onClick={save}>{t('save')}</button></Head>
    {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} />}
    {!v ? <Bar on={r.loading} /> : <div className="half" data-tour-scope="general-form">
      <div className="card"><header><h2>{t('addressAndLanguage')}</h2></header><div className="body stack">
        <Field label={t('publicUrl')} tip={t('publicUrlTip')}>{(id) => <input id={id} className="input" type="url" data-tour="general-url" spellCheck={false} autoComplete="off" placeholder="https://logs.example.com" value={v.publicUrl} onChange={(e) => setV({ ...v, publicUrl: e.target.value })} />}</Field>
        {v.publicUrl !== r.data!.detected && <button className="link" style={{ justifySelf: 'start' }} onClick={() => setV({ ...v, publicUrl: r.data!.detected })}>{tf('useThis', { url: r.data!.detected })}</button>}
        <Field label={t('noticeLanguage')} tip={t('noticeLanguageTip')}>{(id) => <Select id={id} label={t('noticeLanguage')} tour="general-language" width="100%" value={v.language} onChange={(language) => setV({ ...v, language })} options={LANGS.map((l) => ({ value: l.id, label: l.name }))} />}</Field></div></div>
      <div className="card"><header><h2>{t('security')}</h2></header><div className="body stack">
        <Switch label={t('passwordLogin')} tip={t('passwordLoginTip')} tour="general-password-login" disabled={!can('users.manage')} on={v.passwordLogin} onChange={(passwordLogin) => setV({ ...v, passwordLogin })} />
        <div className={'note' + (r.data!.encrypts ? '' : ' warn')}>{t(r.data!.encrypts ? 'encryptsOn' : 'encryptsOff')}</div></div></div>
    </div>}
  </>
}

interface A { ts: string; actor: string; actor_name: string; action: string; target: string; detail: string; ip: string; ok: number }
const GROUPS = ['auth', 'user', 'role', 'sso', 'project', 'key', 'rule', 'channel', 'issue', 'fix', 'dashboard', 'logs', 'backup', 'settings'] as const
const act = (a: string) => tOr(`act.${a}`, a)
function Activity() {
  const { params } = useLocation(), group = params.get('group') ?? '', actor = params.get('actor') ?? '', who = params.get('who') ?? ''
  const path = '/activity' + qs({ action: group && group + '.', actor }), r = useApi<A[]>(path + (path.includes('?') ? '&' : '?') + 'limit=100')
  const [older, setOlder] = useState<A[]>([]), [end, setEnd] = useState(false), [busy, setBusy] = useState(false), [err, setErr] = useState<ApiError>()
  useEffect(() => { setOlder([]); setEnd(false) }, [path])
  const all = [...(r.data ?? []), ...older]
  const more = async () => { setBusy(true); try { const x = await api<A[]>('/activity' + qs({ action: group && group + '.', actor, limit: 100, before: all.at(-1)!.ts })); setOlder([...older, ...x]); setEnd(x.length < 100) } catch (e) { setErr(e as ApiError) } finally { setBusy(false) } }
  return <>
    <Head title={t('activity')} tip={t('activityTip')}>
      {actor && <button className="btn" aria-label={`${t('clearFilter')}: ${who}`} onClick={() => setParams({ actor: null, who: null })}>{who}<Icon n="close" s={14} /></button>}
      <Select label={t('actionKind')} tour="activity-kind" value={group} onChange={(g) => setParams({ group: g })} options={[{ value: '', label: t('allActions') }, ...GROUPS.map((g) => ({ value: g, label: t(`group.${g}` as Key) }))]} />
      <button className="btn icon" aria-label={t('refresh')} onClick={() => { setOlder([]); r.reload() }}><Icon n="refresh" /></button></Head>
    {(r.error ?? err) && <Err e={(r.error ?? err)!} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && (all.length ? <div className="scroll"><table><thead><tr><th>{t('time')}</th><th>{t('who')}</th><th>{t('what')}</th><th>{t('moreInfo')}</th><th>IP</th></tr></thead><tbody>{all.map((a, i) => <tr key={a.ts + i}><td className="soft nowrap">{when(a.ts)}</td><td>{a.actor ? <button className="link plain" onClick={() => setParams({ actor: a.actor, who: a.actor_name })}>{a.actor_name}</button> : <span className="any">{a.actor_name || '–'}</span>}</td><td className={Number(a.ok) ? '' : 'err'}>{act(a.action)}</td><td className="any"><b style={{ fontWeight: 550 }}>{a.target}</b> <span className="soft">{a.detail}</span></td><td className="mono soft nowrap">{a.ip}</td></tr>)}</tbody></table></div> : <Empty title={t('noActivity')} />)}</div>
    {!end && (r.data?.length ?? 0) >= 100 && <button className="btn" style={{ justifySelf: 'center' }} disabled={busy} onClick={more}>{t('more')}</button>}
  </>
}
