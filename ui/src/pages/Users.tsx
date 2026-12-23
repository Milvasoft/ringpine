import { useState } from 'react'
import { ago, t, tf, when, type Key } from '../i18n'
import { copy, useApi } from '../lib'
import { roleName, send, useAct, useCan, useMe } from '../me'
import { Bar, Checks, Confirm, Drawer, Empty, Err, Field, Head, Icon, Switch, useToast } from '../ui'

export interface RoleRow { id: string; name: string; description: string; permissions: string[]; builtIn: boolean; fixedRole: boolean; users: number }
export const useRoles = () => useApi<{ permissions: string[]; roles: RoleRow[] }>('/roles')
interface U { id: string; userName: string; name: string; email: string; roles: string[]; active: boolean; created: string; mustChange: boolean; hasPassword: boolean; twoStep: boolean; first: boolean; fixedPassword: boolean; sso: string[]; lastLogin?: string }

/** Okunurken karışan harfler (0 O, 1 l I) kullanılmaz. */
const makePassword = () => { const abc = 'abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789'; return [...crypto.getRandomValues(new Uint32Array(16))].map((n) => abc[n % abc.length]).join('') }

export function Users() {
  const r = useApi<U[]>('/users'), roles = useRoles(), [edit, setEdit] = useState<U | 'new' | null>(null), [q, setQ] = useState('')
  const name = (id: string) => { const x = roles.data?.roles.find((y) => y.id === id); return x ? roleName(x) : id }
  const rows = r.data?.filter((u) => !q || `${u.name} ${u.userName} ${u.email}`.toLocaleLowerCase().includes(q.toLocaleLowerCase()))
  return <>
    <Head title={t('users')}>{(r.data?.length ?? 0) > 8 && <input className="input find" type="search" aria-label={t('findUser')} placeholder={t('findUser')} value={q} onChange={(e) => setQ(e.target.value)} />}<button className="btn primary" data-tour="user-new" aria-haspopup="dialog" disabled={!roles.data} onClick={() => setEdit('new')}><Icon n="plus" />{t('newUser')}</button></Head>
    {(r.error ?? roles.error) && <Err e={(r.error ?? roles.error)!} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{rows && (rows.length ? <div className="scroll"><table><thead><tr><th>{t('person')}</th><th>{t('roles')}</th><th>{t('signingIn')}</th><th>{t('lastLogin')}</th></tr></thead><tbody>{rows.map((u) => <tr key={u.id} className="open" onClick={() => setEdit(u)}><td><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(u) }}>{u.name}</button> {!u.active && <span className="tag">{t('switchedOff')}</span>}<div className="faint any">{u.userName}{u.email && u.email !== u.userName && ` · ${u.email}`}</div></td><td>{u.roles.map(name).join(', ')}</td><td className="soft">{[u.hasPassword || u.fixedPassword ? t('password') + (u.twoStep ? ` + ${t('otp').toLocaleLowerCase()}` : '') : '', ...u.sso].filter(Boolean).join(', ') || t('notYet')}</td><td className="soft nowrap" title={u.lastLogin && when(u.lastLogin)}>{u.lastLogin ? ago(u.lastLogin) : t('never')}</td></tr>)}</tbody></table></div> : <Empty title={t('noUserFound')} />)}</div>
    {edit && roles.data && <UserForm u={edit === 'new' ? null : edit} roles={roles.data.roles} onSaved={r.reload} onClose={() => setEdit(null)} />}
  </>
}
function UserForm({ u, roles, onSaved, onClose }: { u: U | null; roles: RoleRow[]; onSaved: () => void; onClose: () => void }) {
  const can = useCan(), { me, reload } = useMe(), toast = useToast(), act = useAct()
  const first = { userName: u?.userName ?? '', name: u?.name ?? '', email: u?.email ?? '', roles: u?.roles ?? ['member'], active: u?.active ?? true }
  const [v, setV] = useState(first), [pw, setPw] = useState(''), [done, setDone] = useState(false), [ask, setAsk] = useState<'delete' | 'code' | null>(null)
  const self = u?.id === me.id, dirty = !done && (JSON.stringify(v) !== JSON.stringify(first) || !!pw), set = (x: Partial<typeof v>) => setV({ ...v, ...x })
  const after = () => { setDone(true); onSaved(); if (self) reload() }
  const save = async (close: () => void) => {
    const ok = await act.run(async () => { if (!u) return send('POST', '/users', { ...v, password: pw || null }); await send('PUT', `/users/${u.id}`, v); if (pw) await send('POST', `/users/${u.id}/password`, { password: pw }) })
    if (ok) { toast(t('saved')); after(); close() }
  }
  let shut = () => {}
  return (
    <Drawer title={u ? u.name : t('newUser')} dirty={dirty} onClose={onClose} actions={u && !u.first && !self && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setAsk('delete')}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="user-save" disabled={act.busy || !v.userName.trim() || !v.roles.length || (pw.length > 0 && pw.length < 10) || (!!u && !dirty)} onClick={() => save(close)}>{u ? t('save') : t('create')}</button></> }}>
      <div className="stack" data-tour-scope="user-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('userName')} tip={t('userNameHelp')}>{(id) => <input id={id} className="input" data-autofocus data-tour="user-name" autoComplete="off" spellCheck={false} maxLength={100} value={v.userName} onChange={(e) => set({ userName: e.target.value })} />}</Field>
        <Field label={t('fullName')}>{(id) => <input id={id} className="input" data-tour="user-full-name" autoComplete="off" maxLength={80} value={v.name} onChange={(e) => set({ name: e.target.value })} />}</Field>
        <Field label={t('email')} tip={t('emailTip')}>{(id) => <input id={id} className="input" type="email" data-tour="user-email" autoComplete="off" spellCheck={false} maxLength={200} value={v.email} onChange={(e) => set({ email: e.target.value })} />}</Field>
        <Checks label={t('roles')} tip={t('rolesTip')} tour="user-roles" value={v.roles} onChange={(x) => set({ roles: x })} items={roles.map((r) => ({ id: r.id, label: roleName(r), note: r.description || (r.builtIn ? t(`roleText.${r.id}` as Key) : ''), disabled: !r.permissions.every(can) || (u?.first && r.id === 'admin') }))} />
        {!(u?.fixedPassword || (self && u)) && <Field label={t(u ? 'newTempPassword' : 'tempPassword')} tip={t(u ? 'newTempPasswordTip' : 'tempPasswordTip')} error={pw && pw.length < 10 ? t('passwordShort') : undefined}>{(id) => <div className="row"><input id={id} className="input mono" data-tour="user-password" autoComplete="off" spellCheck={false} maxLength={200} value={pw} onChange={(e) => setPw(e.target.value)} /><button className="btn" data-tour="user-password-make" onClick={() => { const x = makePassword(); setPw(x); copy(x).then(() => toast(t('passwordCopied')), () => {}) }}>{t('generate')}</button></div>}</Field>}
        {u && !u.first && !self && <Switch label={t('active')} tip={t('activeTip')} tour="user-active" on={v.active} onChange={(active) => set({ active })} />}
        {u?.twoStep && !self && <div className="row"><span className="grow">{t('twoStepIsOn')}</span><button className="btn small" data-tour-act="never" onClick={() => setAsk('code')}>{t('turnOff')}</button></div>}
        {u && <p className="faint">{t('created')}: {when(u.created)}</p>}</div>
      {ask === 'delete' && <Confirm text={tf('deleteUser', { name: u!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/users/${u!.id}`))) { after(); shut() } }} onClose={() => setAsk(null)} />}
      {ask === 'code' && <Confirm text={tf('resetTwoStep', { name: u!.name })} yes={t('turnOff')} onYes={async () => { if (await act.run(() => send('DELETE', `/users/${u!.id}/two-step`))) { after(); shut() } }} onClose={() => setAsk(null)} />}
    </Drawer>
  )
}

export function Roles() {
  const r = useRoles(), [edit, setEdit] = useState<RoleRow | 'new' | null>(null)
  return <>
    <Head title={t('roles')} tip={t('rolesPageTip')}><button className="btn primary" data-tour="role-new" aria-haspopup="dialog" disabled={!r.data} onClick={() => setEdit('new')}><Icon n="plus" />{t('newRole')}</button></Head>
    {r.error && <Err e={r.error} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && <div className="scroll"><table><thead><tr><th>{t('role')}</th><th>{t('permissions')}</th><th className="num">{t('people')}</th></tr></thead><tbody>{r.data.roles.map((x) => <tr key={x.id} className="open" onClick={() => setEdit(x)}><td className="nowrap"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(x) }}>{roleName(x)}</button> {x.builtIn && <span className="tag">{t('builtIn')}</span>}{x.description && <div className="faint any">{x.description}</div>}</td><td className="soft">{x.permissions.length === r.data!.permissions.length ? t('everything') : x.permissions.map((p) => t(`perm.${p}` as Key)).join(', ')}</td><td className="num">{x.users}</td></tr>)}</tbody></table></div>}</div>
    {edit && r.data && <RoleForm r={edit === 'new' ? null : edit} all={r.data.permissions} onSaved={r.reload} onClose={() => setEdit(null)} />}
  </>
}
function RoleForm({ r, all, onSaved, onClose }: { r: RoleRow | null; all: string[]; onSaved: () => void; onClose: () => void }) {
  const can = useCan(), { reload } = useMe(), toast = useToast(), act = useAct(), first = { name: r?.name ?? '', description: r?.description ?? '', permissions: r?.permissions ?? ['logs.read'] }
  const [v, setV] = useState(first), [done, setDone] = useState(false), [del, setDel] = useState(false), fixed = r?.fixedRole, dirty = !done && JSON.stringify(v) !== JSON.stringify(first)
  const save = async (close: () => void) => { if (await act.run(() => (r ? send('PUT', `/roles/${r.id}`, v) : send('POST', '/roles', v)))) { setDone(true); toast(t('saved')); onSaved(); reload(); close() } }
  let shut = () => {}
  return (
    <Drawer title={r ? roleName(r) : t('newRole')} dirty={dirty} onClose={onClose} actions={r && !r.builtIn && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return fixed ? <button className="btn" onClick={close}>{t('close')}</button> : <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="role-save" disabled={act.busy || !v.name.trim() || !v.permissions.length || (!!r && !dirty)} onClick={() => save(close)}>{r ? t('save') : t('create')}</button></> }}>
      <div className="stack" data-tour-scope="role-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}{fixed && <p className="note">{t('adminFixed')}</p>}
        {!fixed && <><Field label={t('roleNameLabel')}>{(id) => <input id={id} className="input" data-autofocus data-tour="role-name" maxLength={60} value={v.name} onChange={(e) => setV({ ...v, name: e.target.value })} />}</Field>
          <Field label={t('description')}>{(id) => <input id={id} className="input" data-tour="role-description" maxLength={200} value={v.description} onChange={(e) => setV({ ...v, description: e.target.value })} />}</Field></>}
        <Checks label={t('permissions')} tour="role-permissions" value={v.permissions} onChange={(permissions) => setV({ ...v, permissions })} items={all.map((p) => ({ id: p, label: t(`perm.${p}` as Key), note: t(`permText.${p}` as Key), disabled: fixed || !can(p) }))} /></div>
      {del && <Confirm text={tf('deleteRole', { name: r!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/roles/${r!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}
