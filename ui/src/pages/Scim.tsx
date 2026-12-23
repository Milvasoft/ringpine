import { useState } from 'react'
import { t, tf, when } from '../i18n'
import { useApi } from '../lib'
import { roleName, send, useAct } from '../me'
import { Bar, Code, Confirm, Drawer, Empty, Err, Field, Head, Icon, InfoTip, Select, Switch, useToast } from '../ui'
import { useRoles, type RoleRow } from './Users'

interface P { id: string; name: string; enabled: boolean; hint: string; created: string; defaultRole: string; map: { group: string; role: string }[]; sso: string; users: number; active: number; groups: { name: string; members: number }[] }
interface SsoP { id: string; name: string; kind: string }

export function Scim() {
  const r = useApi<{ url: string; providers: P[] }>('/scim'), roles = useRoles(), sso = useApi<{ providers: SsoP[] }>('/sso'), [edit, setEdit] = useState<P | 'new' | null>(null), ready = r.data && roles.data && sso.data
  return <>
    <Head title={t('adminScim')} tip={t('adminScimTip')}><button className="btn primary" data-tour="scim-new" aria-haspopup="dialog" disabled={!ready} onClick={() => setEdit('new')}><Icon n="plus" />{t('adminScimNew')}</button></Head>
    {(r.error ?? roles.error ?? sso.error) && <Err e={(r.error ?? roles.error ?? sso.error)!} retry={() => { r.reload(); sso.reload() }} />}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.providers.length ? <div className="scroll"><table><thead><tr><th>{t('name')}</th><th>{t('adminToken')}</th><th className="num">{t('adminGroups')}</th><th className="num">{t('people')}</th></tr></thead><tbody>{r.data.providers.map((p) => <tr key={p.id} className="open" onClick={() => ready && setEdit(p)}><td className="nowrap"><button className="link plain" onClick={(e) => { e.stopPropagation(); if (ready) setEdit(p) }}>{p.name}</button>{!p.enabled && <span className="tag" style={{ marginLeft: 6 }}>{t('switchedOff')}</span>}</td><td className="mono soft">{p.hint}</td><td className="num">{p.groups.length}</td><td className="num">{p.active}</td></tr>)}</tbody></table></div> : <Empty title={t('adminScimEmpty')} text={t('adminScimEmptyText')} />)}</div>
    {edit && ready && <Form p={edit === 'new' ? null : edit} url={r.data!.url} roles={roles.data!.roles} sso={sso.data!.providers} onSaved={r.reload} onClose={() => setEdit(null)} />}
  </>
}

function Form({ p, url, roles, sso, onSaved, onClose }: { p: P | null; url: string; roles: RoleRow[]; sso: SsoP[]; onSaved: () => void; onClose: () => void }) {
  const first = { name: p?.name ?? '', enabled: p?.enabled ?? true, defaultRole: p?.defaultRole ?? '', map: p?.map ?? [], sso: p?.sso ?? '' }
  const [v, setV] = useState(first), [done, setDone] = useState(false), [token, setToken] = useState(''), [ask, setAsk] = useState<'delete' | 'token' | null>(null), act = useAct(), toast = useToast()
  const dirty = !done && JSON.stringify(v) !== JSON.stringify(first), set = (x: Partial<typeof v>) => setV({ ...v, ...x }), options = roles.map((r) => ({ value: r.id, label: roleName(r) }))
  const body = () => ({ ...v, map: v.map.filter((m) => m.group.trim()) })
  const save = (close: () => void) => act.run(async () => {
    if (p) { await send('PUT', `/scim/${p.id}`, body()); toast(t('saved')); setDone(true); onSaved(); close() } else { setToken((await send<{ secret: string }>('POST', '/scim', body())).secret); setDone(true); onSaved() }
  })
  let shut = () => {}
  return (
    <Drawer title={p ? p.name : t('adminScimNew')} dirty={dirty} onClose={onClose} actions={p && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setAsk('delete')}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return token ? <button className="btn primary" onClick={close}>{t('close')}</button> : <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="scim-save" disabled={act.busy || !v.name.trim() || (!!p && !dirty)} onClick={() => save(close)}>{t(p ? 'save' : 'create')}</button></> }}>
      <div className="stack" data-tour-scope="scim-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('address')} tip={t('adminScimUrlTip')}>{() => <Code text={url} tour="scim-copy-url" />}</Field>
        {token ? <Field label={t('adminToken')} tip={t('adminTokenOnce')}>{() => <><Code text={token} tour="scim-copy-token" /><p className="soft">{t('adminTokenOnce')}</p></>}</Field> : <>
          {p && <div className="field"><div className="label">{t('adminToken')}</div><div className="row"><span className="mono soft grow">{p.hint}</span><button className="btn small" data-tour="scim-token" data-tour-act="never" onClick={() => setAsk('token')}>{t('adminTokenNew')}</button></div></div>}
          <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="scim-name" autoComplete="off" maxLength={60} placeholder="Entra ID" value={v.name} onChange={(e) => set({ name: e.target.value })} />}</Field>
          <Field label={t('adminScimSso')} tip={t('adminScimSsoTip')}>{(id) => <Select id={id} label={t('adminScimSso')} tour="scim-sso" width="100%" value={v.sso} onChange={(x) => set({ sso: x })} options={[{ value: '', label: t('none') }, ...sso.map((s) => ({ value: s.id, label: s.name }))]} />}</Field>
          <Field label={t('defaultRole')} tip={t('adminScimRoleTip')}>{(id) => <Select id={id} label={t('defaultRole')} tour="scim-default-role" width="100%" value={v.defaultRole} onChange={(defaultRole) => set({ defaultRole })} options={[{ value: '', label: t('adminNoRole') }, ...options]} />}</Field>
          <div className="field"><div className="label"><InfoTip text={t('adminScimMapTip')} />{t('groupMap')}</div>
            {v.map.map((m, i) => <div className="row maprow" key={i}><Select free label={`${t('group')} ${i + 1}`} width="100%" value={m.group} onChange={(group) => set({ map: v.map.map((x, j) => (j === i ? { ...x, group } : x)) })} options={(p?.groups ?? []).map((g) => ({ value: g.name, label: g.name, note: String(g.members) }))} /><Select label={`${t('role')} ${i + 1}`} width={150} value={m.role} onChange={(role) => set({ map: v.map.map((x, j) => (j === i ? { ...x, role } : x)) })} options={options} /><button className="btn ghost icon" aria-label={`${t('remove')}: ${m.group || i + 1}`} onClick={() => set({ map: v.map.filter((_, j) => j !== i) })}><Icon n="close" s={14} /></button></div>)}
            <button className="btn small" style={{ justifySelf: 'start' }} data-tour="scim-map-add" onClick={() => set({ map: [...v.map, { group: '', role: 'member' }] })}><Icon n="plus" s={14} />{t('addGroup')}</button></div>
          <Switch label={t('enabled')} tip={t('adminScimEnabledTip')} tour="scim-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} />
          {p && <p className="faint">{t('created')}: {when(p.created)}</p>}</>}</div>
      {ask === 'delete' && <Confirm text={tf('adminScimDelete', { name: p!.name, n: p!.users })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/scim/${p!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setAsk(null)} />}
      {ask === 'token' && <Confirm text={t('adminTokenAsk')} yes={t('adminTokenNew')} onYes={() => act.run(async () => { setToken((await send<{ secret: string }>('POST', `/scim/${p!.id}/token`)).secret); onSaved() })} onClose={() => setAsk(null)} />}
    </Drawer>
  )
}
