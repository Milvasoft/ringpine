import { useState } from 'react'
import { t, tf, when } from '../i18n'
import { brand, useApi } from '../lib'
import { send, useAct } from '../me'
import { Confirm, Drawer, Err, Field, Icon, Logo, useToast } from '../ui'
import { Pass } from './Login'
import { TwoStep } from './Profile'

interface Key { id: string; name: string; created: string; used: string | null; backedUp: boolean; rp: string }
interface Descriptor { id: string; type: 'public-key'; transports?: AuthenticatorTransport[] }

// Tarayıcının JSON çevirisi her sürümde yok; ikili alanlar burada çevrilir
const from64 = (v: string) => Uint8Array.from(atob(v.replace(/-/g, '+').replace(/_/g, '/')), (c) => c.charCodeAt(0))
const to64 = (b: ArrayBuffer | null) => (b ? btoa(String.fromCharCode(...new Uint8Array(b))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '') : null)
/** Yazılmamış alan null gelirse tarayıcı onu liste sanıp reddeder. */
const clean = <T,>(o: T): T => JSON.parse(JSON.stringify(o), (_, v) => v ?? undefined)
const ids = (l?: Descriptor[]) => l?.map((x) => ({ ...x, id: from64(x.id) }))
const common = (c: PublicKeyCredential) => ({ id: c.id, rawId: to64(c.rawId), type: c.type, authenticatorAttachment: c.authenticatorAttachment, clientExtensionResults: c.getClientExtensionResults() })
/** Pencere kapatıldıysa ya da süre dolduysa hata değildir; kullanıcı vazgeçmiştir. */
const cancelled = (e: unknown) => e instanceof DOMException && (e.name === 'NotAllowedError' || e.name === 'AbortError')
export const hasPasskeys = () => typeof window.PublicKeyCredential === 'function' && window.isSecureContext

async function create(password: string, name: string) {
  const o = clean(await send<{ challenge: string; user: { id: string; name: string; displayName: string }; excludeCredentials?: Descriptor[] } & Omit<PublicKeyCredentialCreationOptions, 'challenge' | 'user' | 'excludeCredentials'>>('POST', '/me/passkeys/options', { password }))
  let c: PublicKeyCredential | null
  try { c = (await navigator.credentials.create({ publicKey: { ...o, challenge: from64(o.challenge), user: { ...o.user, id: from64(o.user.id) }, excludeCredentials: ids(o.excludeCredentials) } })) as PublicKeyCredential | null }
  catch (e) { if (cancelled(e)) return false; throw new Error((e as DOMException).name === 'InvalidStateError' ? 'passkey_here' : 'passkey_failed') }
  if (!c) return false
  const r = c.response as AuthenticatorAttestationResponse
  await send('POST', '/me/passkeys', { name, credential: { ...common(c), response: { clientDataJSON: to64(r.clientDataJSON), attestationObject: to64(r.attestationObject), transports: r.getTransports?.() ?? [] } } })
  return true
}
/** Dönüş: girildi mi; kullanıcı vazgeçtiyse false. */
export async function signInWithPasskey() {
  const o = clean(await send<{ challenge: string; allowCredentials?: Descriptor[] } & Omit<PublicKeyCredentialRequestOptions, 'challenge' | 'allowCredentials'>>('POST', '/auth/passkey/options'))
  let c: PublicKeyCredential | null
  try { c = (await navigator.credentials.get({ publicKey: { ...o, challenge: from64(o.challenge), allowCredentials: ids(o.allowCredentials) } })) as PublicKeyCredential | null }
  catch (e) { if (cancelled(e)) return false; throw new Error('passkey_failed') }
  if (!c) return false
  const r = c.response as AuthenticatorAssertionResponse
  await send('POST', '/auth/passkey', { credential: { ...common(c), response: { clientDataJSON: to64(r.clientDataJSON), authenticatorData: to64(r.authenticatorData), signature: to64(r.signature), userHandle: to64(r.userHandle) } } })
  return true
}

/** Profildeki satır ve anahtarların listesi. */
export function Passkeys({ onChange }: { onChange: () => void }) {
  const r = useApi<Key[]>('/me/passkeys'), [add, setAdd] = useState(false), [edit, setEdit] = useState<Key | null>(null)
  const again = () => { r.reload(); onChange() }
  return <>
    <div className="item row"><div className="grow"><b>{t('adminPasskeys')}</b><p className="soft">{t(hasPasskeys() ? 'adminPasskeysText' : 'adminPasskeysNot')}</p></div><button className="btn small" data-tour="profile-passkey-add" aria-haspopup="dialog" disabled={!hasPasskeys()} onClick={() => setAdd(true)}>{t('adminPasskeyAdd')}</button></div>
    {r.error && <div className="item"><Err e={r.error} retry={r.reload} /></div>}
    {r.data?.map((k) => <div key={k.id} className="item row"><Icon n="key" /><div className="grow any"><b>{k.name}</b><p className="soft">{k.used ? tf('adminPasskeyUsed', { time: when(k.used) }) : tf('adminPasskeyMade', { time: when(k.created) })}{k.rp !== location.hostname && ` · ${tf('adminPasskeyOther', { host: k.rp })}`}</p></div><button className="btn small" aria-label={`${t('change')}: ${k.name}`} aria-haspopup="dialog" onClick={() => setEdit(k)}>{t('change')}</button></div>)}
    {add && <AddPasskey onClose={() => setAdd(false)} onDone={again} />}
    {edit && <EditPasskey k={edit} onClose={() => setEdit(null)} onDone={again} />}
  </>
}

function AddPasskey({ onClose, onDone }: { onClose: () => void; onDone: () => void }) {
  const [pw, setPw] = useState(''), [name, setName] = useState(''), [done, setDone] = useState(false), act = useAct(), toast = useToast()
  const save = (close: () => void) => act.run(async () => { if (await create(pw, name.trim())) { setDone(true); toast(t('adminPasskeyAdded')); onDone(); close() } })
  return (
    <Drawer title={t('adminPasskeyAdd')} dirty={!done && !!(pw || name)} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="passkey-create" disabled={act.busy || !pw || !name.trim()} onClick={() => save(close)}>{t('next')}</button></>}>
      <div className="stack" data-tour-scope="passkey-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}<p className="soft">{t('adminPasskeyIntro')}</p>
        <Field label={t('name')} tip={t('adminPasskeyNameTip')}>{(id) => <input id={id} className="input" data-autofocus data-tour="passkey-name" autoComplete="off" maxLength={60} placeholder={t('adminPasskeyNameHint')} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
        <Field label={t('passwordNow')}>{(id) => <Pass id={id} value={pw} set={setPw} tour="passkey-password" />}</Field></div>
    </Drawer>
  )
}

function EditPasskey({ k, onClose, onDone }: { k: Key; onClose: () => void; onDone: () => void }) {
  const [name, setName] = useState(k.name), [pw, setPw] = useState(''), [ask, setAsk] = useState(false), [done, setDone] = useState(false), act = useAct(), toast = useToast()
  let shut = () => {}
  const finish = (text: string) => { setDone(true); toast(text); onDone(); shut() }
  return (
    <Drawer title={k.name} dirty={!done && name !== k.name} onClose={onClose} footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="passkey-save" disabled={act.busy || !name.trim() || name === k.name} onClick={async () => { if (await act.run(() => send('PUT', `/me/passkeys/${k.id}`, { name }))) finish(t('saved')) }}>{t('save')}</button></> }}>
      <div className="stack" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
        <Field label={t('name')}>{(id) => <input id={id} className="input" data-autofocus data-tour="passkey-name" autoComplete="off" maxLength={60} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
        <h3>{t('remove')}</h3><p className="soft">{t('adminPasskeyRemoveText')}</p>
        <Field label={t('passwordNow')}>{(id) => <Pass id={id} value={pw} set={setPw} />}</Field>
        <button className="btn danger" style={{ justifySelf: 'start' }} data-tour-act="never" disabled={act.busy || !pw} onClick={() => setAsk(true)}>{t('remove')}</button></div>
      {ask && <Confirm text={tf('adminPasskeyRemove', { name: k.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('POST', `/me/passkeys/${k.id}/remove`, { password: pw }))) finish(t('adminPasskeyRemoved')) }} onClose={() => setAsk(false)} />}
    </Drawer>
  )
}

/** Kural ikinci adım istiyor ama hesapta yok: kurulana kadar başka sayfa açılmaz. */
export function SecondStep({ onDone, onSignOut }: { onDone: () => void; onSignOut: () => void }) {
  const [open, setOpen] = useState<'code' | 'key' | null>(null)
  return (
    <div className="login"><div className="card" data-tour-scope="second-step"><div className="brand" translate="no"><Logo />{brand.name}</div>
      <h1>{t('adminSecondTitle')}</h1><p className="soft">{t('adminSecondText')}</p>
      {hasPasskeys() && <button className="btn primary" data-tour="second-step-passkey" aria-haspopup="dialog" onClick={() => setOpen('key')}><Icon n="key" />{t('adminPasskeyAdd')}</button>}
      <button className={'btn' + (hasPasskeys() ? '' : ' primary')} data-tour="second-step-code" aria-haspopup="dialog" onClick={() => setOpen('code')}>{t('adminSecondCode')}</button>
      <button type="button" className="btn ghost" onClick={onSignOut}>{t('signOut')}</button></div>
      {open === 'key' && <AddPasskey onClose={() => setOpen(null)} onDone={onDone} />}
      {open === 'code' && <TwoStep onClose={() => { setOpen(null); onDone() }} />}
    </div>
  )
}
