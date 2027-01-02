import { useEffect, useRef, useState } from 'react'
import { t, tErr, tf, type Key } from '../i18n'
import { go, setParams, type ApiError } from '../lib'
import { send, type AuthState } from '../me'
import { Field, Icon } from '../ui'
import { useForest } from './LoginForest'
import { Shell } from './LoginShell'
import { hasPasskeys, signInWithPasskey } from './Passkeys'

/** Parola kutusu: yazılanı gösterme düğmesi ve büyük harf uyarısıyla. */
export function Pass({ id, value, set, tour, fresh = false, auto = false }: { id: string; value: string; set: (v: string) => void; tour?: string; fresh?: boolean; auto?: boolean }) {
  const [shown, setShown] = useState(false), [caps, setCaps] = useState(false), look = (e: React.KeyboardEvent) => setCaps(e.getModifierState('CapsLock'))
  return <>
    <div className="pass"><input id={id} name={id} className="input" type={shown ? 'text' : 'password'} data-tour={tour} autoFocus={auto} autoComplete={fresh ? 'new-password' : 'current-password'} autoCapitalize="none" spellCheck={false} maxLength={200} value={value} onChange={(e) => set(e.target.value)} onKeyDown={look} onKeyUp={look} onBlur={() => setCaps(false)} />
      <button type="button" aria-label={t('showPassword')} aria-pressed={shown} onClick={() => setShown(!shown)}><Icon n={shown ? 'eyeoff' : 'eye'} s={18} /></button></div>
    {caps && <span className="soft" role="status">{t('capsLock')}</span>}
  </>
}

/** SSO dönüşündeki hata kodu adresten okunur ve temizlenir. */
export function ssoError() {
  const code = new URLSearchParams(location.search).get('sso')
  return code && /^sso_[a-z_]+$/.test(code) ? tErr({ message: code }) : ''
}

// Sunucuya ulaşılamadığında da son bilinen ekran kalsın
let lastPage: AuthState['loginPage'] = 'classic'

export function Login({ state, error, onDone }: { state?: AuthState; error?: ApiError; onDone: () => void }) {
  const [v, setV] = useState({ user: '', name: '', a: '', b: '', code: '' }), [err, setErr] = useState(ssoError), [busy, setBusy] = useState(false), [step, setStep] = useState(false), [showForm, setShowForm] = useState(false)
  if (state) lastPage = state.loginPage ?? 'forest'
  const box = useRef<HTMLInputElement>(null), forest = useForest(lastPage === 'forest')
  const set = (k: keyof typeof v) => (x: string) => { forest.pulse(); if (err) setErr(''); setV((o) => ({ ...o, [k]: x })) }
  useEffect(() => { if (new URLSearchParams(location.search).has('sso')) setParams({ sso: null }, true) }, [])
  useEffect(() => { if (step) box.current?.focus() }, [step])
  useEffect(() => forest.fail(!!err), [!!err]) // eslint-disable-line
  useEffect(() => forest.wait(busy), [busy]) // eslint-disable-line
  const setup = state?.setup, form = setup || state?.passwordLogin || showForm || !state?.sso.length
  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    const empty = [...(e.currentTarget as HTMLFormElement).querySelectorAll('input')].find((x) => x.name !== 'username' && x.name !== 'name' && !x.value)
    if (empty) return empty.focus()
    if (setup && v.a.length < state.minPassword) return setErr(tf('adminPasswordShort', { n: state.minPassword }))
    if (setup && v.a !== v.b) return setErr(t('passwordDiffers'))
    setBusy(true); setErr('')
    try { await send('POST', setup ? '/auth/setup' : '/auth/login', { userName: v.user.trim() || null, name: v.name, password: v.a, code: step ? v.code : null }); await forest.enter(); onDone() }
    catch (x) {
      const { status: s, message: m } = x as ApiError
      if (m === 'code_needed') setStep(true)
      else { setErr(m === 'http_401' ? t('badLogin') : s === 429 ? t('tooMany') : m === 'http_503' ? t('starting') : tErr(x as Error)); if (s === 409) onDone() }
    } finally { setBusy(false) }
  }
  const passkey = async () => {
    setBusy(true); setErr('')
    try { if (await signInWithPasskey()) { await forest.enter(); onDone() } } catch (x) { setErr((x as ApiError).status === 429 ? t('tooMany') : tErr(x as Error)) } finally { setBusy(false) }
  }
  if (error || !state) return <Shell scope="login-form" forest={forest}>{error && <p className="note bad" role="alert">{tErr(error)}</p>}</Shell>
  const to = location.pathname + location.search
  return (
    <Shell onSubmit={submit} scope="login-form" forest={forest}>
      <div className="hello"><h1>{t(setup ? 'setupTitle' : step ? 'otp' : 'signIn')}</h1><p className="soft any">{setup ? t('setupText') : step ? t('codeText') : tf('signInTo', { host: location.host })}</p></div>
      {err && <p className="note bad" role="alert">{err}</p>}
      {step ? <>
        <Field label={t('otp')}>{(id) => <input id={id} ref={box} className="input mono code" data-tour="login-code" autoComplete="one-time-code" autoCapitalize="characters" spellCheck={false} maxLength={20} value={v.code} onChange={(e) => set('code')(e.target.value)} />}</Field>
        <button className="btn primary" data-tour="login-code-submit" disabled={busy}>{busy && <i className="spin" />}{t(busy ? 'signInBusy' : 'signIn')}</button>
        <button type="button" className="btn ghost" onClick={() => { setStep(false); setV((o) => ({ ...o, a: '', code: '' })); setErr('') }}>{t('back')}</button>
      </> : <>
        {!setup && state.sso.map((s) => <a key={s.id} className="btn" data-tour="login-sso" href={`/api/auth/sso/${s.id}?to=${encodeURIComponent(to)}`}><Icon n="key" />{tf('continueWith', { name: s.name })}</a>)}
        {!setup && state.passkeys && hasPasskeys() && <button type="button" className="btn" data-tour="login-passkey" disabled={busy} onClick={passkey}><Icon n="key" />{t('adminPasskeySignIn')}</button>}
        {!setup && form && (state.sso.length > 0 || (state.passkeys && hasPasskeys())) && <div className="or"><span>{t('or')}</span></div>}
        {form ? <>
          <Field label={t('userName')} tip={setup ? t('firstUserTip') : undefined}>{(id) => <input id={id} name="username" className="input" data-tour="login-user" autoFocus autoComplete="username" autoCapitalize="none" spellCheck={false} maxLength={200} placeholder={setup ? 'admin' : undefined} value={v.user} onChange={(e) => set('user')(e.target.value)} />}</Field>
          {setup && <Field label={t('yourName')}>{(id) => <input id={id} name="name" className="input" data-tour="login-name" autoComplete="name" maxLength={80} value={v.name} onChange={(e) => set('name')(e.target.value)} />}</Field>}
          <Field label={t('password')}>{(id) => <Pass id={id} value={v.a} set={set('a')} tour="login-password" fresh={!!setup} />}</Field>
          {setup && <Field label={t('passwordAgain')}>{(id) => <Pass id={id} value={v.b} set={set('b')} tour="login-password-again" fresh />}</Field>}
          <button className="btn primary" data-tour="login-submit" disabled={busy}>{busy && <i className="spin" />}{t(setup ? 'createAccount' : busy ? 'signInBusy' : 'signIn')}</button>
        </> : <button type="button" className="btn ghost" onClick={() => setShowForm(true)}>{t('firstAccountLogin')}</button>}
      </>}
    </Shell>
  )
}

/** Yöneticinin verdiği geçici parola ilk girişte değiştirilir. */
export function MustChange({ min, onDone, onSignOut }: { min: number; onDone: () => void; onSignOut: () => void }) {
  const [now, setNow] = useState(''), [a, setA] = useState(''), [b, setB] = useState(''), [err, setErr] = useState(''), [busy, setBusy] = useState(false)
  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    if (a.length < min) return setErr(tf('adminPasswordShort', { n: min }))
    if (a !== b) return setErr(t('passwordDiffers'))
    if (a === now) return setErr(t('passwordSame'))
    setBusy(true); setErr('')
    try { await send('POST', '/me/password', { current: now, password: a }); onDone(); go(location.pathname + location.search, true) } catch (x) { setErr(tErr(x as Error)) } finally { setBusy(false) }
  }
  return (
    <Shell onSubmit={submit} scope="change-password-form">
      <div className="hello"><h1>{t('mustChangeTitle')}</h1><p className="soft">{t('mustChangeText')}</p></div>{err && <p className="note bad" role="alert">{err}</p>}
      {([['passwordNow', now, setNow, false], ['passwordNew', a, setA, true], ['passwordAgain', b, setB, true]] as [Key, string, (v: string) => void, boolean][]).map(([k, v, s, fresh], i) => <Field key={k} label={t(k)}>{(id) => <Pass id={id} value={v} set={s} fresh={fresh} auto={i === 0} />}</Field>)}
      <button className="btn primary" disabled={busy || !now || !a}>{t('save')}</button><button type="button" className="btn ghost" onClick={onSignOut}>{t('signOut')}</button>
    </Shell>
  )
}
