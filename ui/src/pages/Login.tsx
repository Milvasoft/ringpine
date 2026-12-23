import { useState } from 'react'
import { t, tErr } from '../i18n'
import { api, brand, type ApiError } from '../lib'
import { Field, Logo } from '../ui'

export function Login({ state, error, onDone }: { state?: { ready: boolean; setup: boolean }; error?: ApiError; onDone: () => void }) {
  const [a, setA] = useState(''), [b, setB] = useState(''), [err, setErr] = useState(''), [busy, setBusy] = useState(false)
  const setup = state?.setup
  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    if (setup && a.length < 10) return setErr(t('passwordShort'))
    if (setup && a !== b) return setErr(t('passwordDiffers'))
    setBusy(true); setErr('')
    try { await api(setup ? '/auth/setup' : '/auth/login', { method: 'POST', body: { password: a } }); onDone() }
    catch (x) { const s = (x as ApiError).status; setErr(s === 401 ? t('badPassword') : s === 429 ? t('tooMany') : s === 503 ? t('starting') : tErr(x as Error)); if (s === 409) onDone() }
    finally { setBusy(false) }
  }
  return (
    <div className="login">
      <form className="card" onSubmit={submit} data-tour-scope="login-form">
        <div className="brand"><Logo />{brand.name}</div>
        {error ? <p className="note bad" role="alert">{tErr(error)}</p> : !state?.ready ? <p className="note" role="status">{t('starting')}</p> : <>
          {setup && <><h1>{t('setupTitle')}</h1><p className="soft">{t('setupText')}</p></>}
          <Field label={t('password')} error={setup ? undefined : err}>{(id) => <input id={id} className="input" type="password" data-tour="login-password" autoFocus autoComplete={setup ? 'new-password' : 'current-password'} value={a} onChange={(e) => setA(e.target.value)} />}</Field>
          {setup && <Field label={t('passwordAgain')} error={err}>{(id) => <input id={id} className="input" type="password" data-tour="login-password-again" autoComplete="new-password" value={b} onChange={(e) => setB(e.target.value)} />}</Field>}
          <button className="btn primary" data-tour="login-submit" disabled={busy || !a}>{setup ? t('save') : t('signIn')}</button>
        </>}
      </form>
    </div>
  )
}
