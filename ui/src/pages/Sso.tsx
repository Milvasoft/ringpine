import { useState } from 'react'
import { t, tErr, tf, type Key } from '../i18n'
import { useApi } from '../lib'
import { roleName, send, useAct } from '../me'
import { Bar, Code, Confirm, Drawer, Empty, Err, Field, Head, Icon, InfoTip, Select, Switch, useToast } from '../ui'
import { useRoles, type RoleRow } from './Users'

interface P { id: string; kind: 'oidc' | 'ldap'; name: string; enabled: boolean; authority: string; clientId: string; hasSecret: boolean; scopes: string; groupsClaim: string; autoCreate: boolean; defaultRole: string; domains: string[]; map: { group: string; role: string }[]; baseDn: string; userFilter: string; users: number }
type Preset = 'google' | 'entra' | 'keycloak' | 'oidc' | 'ldap'
const PRESETS: Record<Preset, { name: string; authority: string; hint: string }> = {
  google: { name: 'Google', authority: 'https://accounts.google.com', hint: '' },
  entra: { name: 'Microsoft', authority: '', hint: 'https://login.microsoftonline.com/<tenant-id>/v2.0' },
  keycloak: { name: 'Keycloak', authority: '', hint: 'https://id.example.com/realms/company' },
  oidc: { name: '', authority: '', hint: 'https://id.example.com' },
  ldap: { name: 'LDAP', authority: '', hint: 'ldaps://ldap.example.com' },
}

export function Sso() {
  const r = useApi<{ callback: string; providers: P[] }>('/sso'), roles = useRoles(), [edit, setEdit] = useState<P | 'new' | null>(null)
  return <>
    <Head title={t('sso')} tip={t('ssoTip')}><button className="btn primary" data-tour="sso-new" aria-haspopup="dialog" disabled={!roles.data || !r.data} onClick={() => setEdit('new')}><Icon n="plus" />{t('newProvider')}</button></Head>
    {(r.error ?? roles.error) && <Err e={(r.error ?? roles.error)!} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.providers.length ? <div className="scroll"><table><thead><tr><th>{t('name')}</th><th>{t('address')}</th><th className="num">{t('people')}</th></tr></thead><tbody>{r.data.providers.map((p) => <tr key={p.id} className="open" onClick={() => setEdit(p)}><td className="nowrap"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(p) }}>{p.name}</button> <span className="tag">{p.kind === 'ldap' ? 'LDAP' : 'OpenID Connect'}</span>{!p.enabled && <span className="tag" style={{ marginLeft: 6 }}>{t('switchedOff')}</span>}</td><td className="mono soft any">{p.authority}</td><td className="num">{p.users}</td></tr>)}</tbody></table></div> : <Empty title={t('noSso')} text={t('noSsoText')} />)}</div>
    {edit && r.data && roles.data && <Form p={edit === 'new' ? null : edit} callback={r.data.callback} roles={roles.data.roles} onSaved={r.reload} onClose={() => setEdit(null)} />}
  </>
}

function Form({ p, callback, roles, onSaved, onClose }: { p: P | null; callback: string; roles: RoleRow[]; onSaved: () => void; onClose: () => void }) {
  const first = { name: p?.name ?? 'Google', enabled: p?.enabled ?? true, authority: p?.authority ?? PRESETS.google.authority, clientId: p?.clientId ?? '', scopes: p?.scopes ?? '', groupsClaim: p?.groupsClaim ?? '', autoCreate: p?.autoCreate ?? false, defaultRole: p?.defaultRole || 'viewer', domains: p?.domains.join(', ') ?? '', map: p?.map ?? [], baseDn: p?.baseDn ?? '', userFilter: p?.userFilter ?? '' }
  const [v, setV] = useState(first), [preset, setPreset] = useState<Preset>(p ? (p.kind === 'ldap' ? 'ldap' : 'oidc') : 'google'), [secret, setSecret] = useState(''), [done, setDone] = useState(false), [del, setDel] = useState(false), [tested, setTested] = useState<{ ok: boolean; text: string }>(), act = useAct(), toast = useToast()
  const ldap = preset === 'ldap', dirty = !done && (JSON.stringify(v) !== JSON.stringify(first) || !!secret), set = (x: Partial<typeof v>) => { setV({ ...v, ...x }); setTested(undefined) }
  const choose = (x: string) => { const n = PRESETS[x as Preset]; setPreset(x as Preset); set({ name: n.name, authority: n.authority }) }
  const body = () => ({ ...v, kind: ldap ? 'ldap' : 'oidc', secret: secret || null, domains: ldap ? [] : v.domains.split(/[,;\s]+/).filter(Boolean), map: v.map.filter((m) => m.group.trim()) })
  const save = async (close: () => void) => { if (await act.run(() => (p ? send('PUT', `/sso/${p.id}`, body()) : send('POST', '/sso', body())))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const test = () => act.run(async () => { setTested(undefined); const { error } = await send<{ error: string }>('POST', '/sso/test' + (p ? `?id=${p.id}` : ''), body()); setTested({ ok: !error, text: error ? `${t('testFailed')} ${tErr({ message: error })}` : t('ssoTestOk') }) })
  const options = roles.map((r) => ({ value: r.id, label: roleName(r) }))
  const input = (k: 'name' | 'authority' | 'clientId' | 'scopes' | 'groupsClaim' | 'domains' | 'baseDn' | 'userFilter', label: Key, tour: string, hint = '', tip?: Key) => <Field label={t(label)} tip={tip && t(tip)}>{(id) => <input id={id} className={'input' + (k === 'name' ? '' : ' mono')} data-tour={tour} autoComplete="off" spellCheck={false} placeholder={hint} value={v[k]} onChange={(e) => set({ [k]: e.target.value })} />}</Field>
  let shut = () => {}
  return (
    <Drawer title={p ? p.name : t('newProvider')} dirty={dirty} onClose={onClose} actions={p && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" data-tour="sso-test" disabled={act.busy || !v.authority} onClick={test}>{t('test')}</button><span className="grow" /><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="sso-save" disabled={act.busy || !v.name.trim() || !v.authority.trim() || (!!p && !dirty)} onClick={() => save(close)}>{t('save')}</button></> }}>
      <div className="stack" data-tour-scope="sso-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}{tested && <p className={'note' + (tested.ok ? '' : ' bad')} role="status">{tested.text}</p>}
        {!p && <Field label={t('providerKind')}>{(id) => <Select id={id} label={t('providerKind')} tour="sso-kind" width="100%" value={preset} onChange={choose} options={[{ value: 'google', label: 'Google' }, { value: 'entra', label: 'Microsoft Entra ID' }, { value: 'keycloak', label: 'Keycloak' }, { value: 'oidc', label: t('otherOidc') }, { value: 'ldap', label: 'LDAP / Active Directory' }]} />}</Field>}
        {!ldap && <Field label={t('callbackUrl')} tip={t('callbackTip')}>{() => <Code text={callback} tour="sso-copy-callback" />}</Field>}
        {input('name', 'buttonName', 'sso-name', '', ldap ? undefined : 'buttonNameTip')}
        {preset !== 'google' && input('authority', ldap ? 'ldapUrl' : 'issuer', 'sso-authority', PRESETS[preset].hint, ldap ? 'ldapUrlTip' : 'issuerTip')}
        {ldap && v.authority.startsWith('ldap://') && <p className="note warn">{t('ldapPlain')}</p>}
        {input('clientId', ldap ? 'bindDn' : 'clientId', 'sso-client', ldap ? 'cn=reader,dc=example,dc=com' : '', ldap ? 'bindTip' : undefined)}
        <Field label={t(ldap ? 'bindPassword' : 'clientSecret')} tip={t('secretTip')}>{(id) => <input id={id} className="input mono" type="password" data-tour="sso-secret" autoComplete="new-password" placeholder={p?.hasSecret ? t('secretKeep') : ''} value={secret} onChange={(e) => { setSecret(e.target.value); setTested(undefined) }} />}</Field>
        {ldap && <>{input('baseDn', 'baseDn', 'sso-base', 'dc=example,dc=com')}{input('userFilter', 'userFilter', 'sso-filter', '(|(uid={0})(sAMAccountName={0})(mail={0}))', 'userFilterTip')}</>}
        <h3>{t('whoGetsIn')}</h3>
        {!ldap && input('domains', 'domains', 'sso-domains', 'example.com', 'domainsTip')}
        <Switch label={t('autoCreate')} tip={t('autoCreateTip')} tour="sso-auto-create" on={v.autoCreate} onChange={(autoCreate) => set({ autoCreate })} />
        {v.autoCreate && <Field label={t('defaultRole')}>{(id) => <Select id={id} label={t('defaultRole')} tour="sso-default-role" width="100%" value={v.defaultRole} onChange={(defaultRole) => set({ defaultRole })} options={options} />}</Field>}
        <div className="field"><div className="label"><InfoTip text={t('groupMapTip')} />{t('groupMap')}</div>
          {v.map.map((m, i) => <div className="row maprow" key={i}><input className="input mono" aria-label={`${t('group')} ${i + 1}`} autoComplete="off" spellCheck={false} placeholder={ldap ? 'cn=ops,ou=groups,dc=example,dc=com' : 'ops'} value={m.group} onChange={(e) => set({ map: v.map.map((x, j) => (j === i ? { ...x, group: e.target.value } : x)) })} /><Select label={`${t('role')} ${i + 1}`} width={150} value={m.role} onChange={(role) => set({ map: v.map.map((x, j) => (j === i ? { ...x, role } : x)) })} options={options} /><button className="btn ghost icon" aria-label={`${t('remove')}: ${m.group || i + 1}`} onClick={() => set({ map: v.map.filter((_, j) => j !== i) })}><Icon n="close" s={14} /></button></div>)}
          <button className="btn small" style={{ justifySelf: 'start' }} data-tour="sso-map-add" onClick={() => set({ map: [...v.map, { group: '', role: 'member' }] })}><Icon n="plus" s={14} />{t('addGroup')}</button></div>
        {!ldap && v.map.length > 0 && input('groupsClaim', 'groupsClaim', 'sso-claim', 'groups', 'groupsClaimTip')}
        {!ldap && preset !== 'google' && input('scopes', 'scopes', 'sso-scopes', 'profile email', 'scopesTip')}
        <Switch label={t('enabled')} tour="sso-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} /></div>
      {del && <Confirm text={tf('deleteProvider', { name: p!.name, n: p!.users })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/sso/${p!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}
