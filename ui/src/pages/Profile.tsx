import { useEffect, useState } from 'react'
import qrcode from 'qrcode-generator'
import { t, tErr, tf } from '../i18n'
import { setParams, useLocation } from '../lib'
import { roleName, send, useAct, useMe } from '../me'
import { Code, Confirm, Drawer, Err, Field, Head, Icon, Switch, useToast } from '../ui'
import { ConnectedApps } from './Authorize'
import { Pass } from './Login'
import { Passkeys } from './Passkeys'
import { Sessions } from './Sessions'

export function Profile() {
  const { me, sso, reload } = useMe(), toast = useToast(), { params } = useLocation(), act = useAct()
  const [name, setName] = useState(me.name), [email, setEmail] = useState(me.email), [open, setOpen] = useState<'password' | 'on' | 'off' | null>(null), [out, setOut] = useState(false), [unlink, setUnlink] = useState<{ id: string; name: string } | null>(null)
  const code = params.get('sso'), [version, setVersion] = useState(0)
  useEffect(() => { if (code) { toast(tErr({ message: code })); setParams({ sso: null }, true) } }, [code, toast])
  const own = me.hasPassword || me.fixedPassword
  const save = (body: object) => act.run(async () => { await send('PUT', '/me', body); toast(t('saved')); reload() })
  return (
    <div className="page">
      <Head title={t('profile')} extra={me.roles.map((r) => <span key={r.id} className="tag">{roleName(r)}</span>)}><button className="btn" data-tour="profile-sign-out-all" aria-haspopup="dialog" onClick={() => setOut(true)}>{t('signOutAll')}</button></Head>
      {act.err && <Err e={act.err} />}
      <div className="half">
        <form className="card" data-tour-scope="profile-form" onSubmit={(e) => { e.preventDefault(); save({ name, email }) }}><header><h2>{t('aboutYou')}</h2></header><div className="body stack">
          <Field label={t('userName')} tip={t('userNameTip')}>{(id) => <input id={id} className="input" value={me.userName} readOnly disabled />}</Field>
          <Field label={t('yourName')}>{(id) => <input id={id} className="input" data-tour="profile-name" autoComplete="name" maxLength={80} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
          <Field label={t('email')}>{(id) => <input id={id} className="input" type="email" data-tour="profile-email" autoComplete="email" spellCheck={false} maxLength={200} value={email} onChange={(e) => setEmail(e.target.value)} />}</Field>
          <div className="end"><button className="btn primary" data-tour="profile-save" disabled={act.busy || !name.trim() || (name === me.name && email === me.email)}>{t('save')}</button></div></div></form>
        <div className="card"><header><h2>{t('signingIn')}</h2></header>
          <div className="item row"><div className="grow"><b>{t('password')}</b><p className="soft">{me.fixedPassword ? t('passwordEnv') : me.hasPassword ? t('passwordSet') : t('passwordNone')}</p></div>{me.hasPassword && !me.fixedPassword && <button className="btn small" data-tour="profile-password" aria-haspopup="dialog" onClick={() => setOpen('password')}>{t('change')}</button>}</div>
          {own && <div className="item row"><div className="grow"><b>{t('twoStep')}</b> {me.twoStep && <span className="tag">{t('on')}</span>}<p className="soft">{me.twoStep ? tf('recoveryLeft', { n: me.recoveryLeft }) : t('twoStepText')}</p></div><button className="btn small" data-tour="profile-two-step" aria-haspopup="dialog" onClick={() => setOpen(me.twoStep ? 'off' : 'on')}>{t(me.twoStep ? 'turnOff' : 'turnOn')}</button></div>}
          {own && <Passkeys onChange={reload} />}
          {sso.map((p) => { const linked = me.links.includes(p.id); return <div key={p.id} className="item row"><div className="grow"><b>{p.name}</b><p className="soft">{t(linked ? 'linked' : 'notLinked')}</p></div>{linked ? own && <button className="btn small" onClick={() => setUnlink(p)}>{t('unlink')}</button> : <a className="btn small" data-tour="profile-link" href={`/api/auth/sso/${p.id}?link=1&to=/profile`}>{t('link')}</a>}</div> })}</div>
        <div className="card"><header><h2>{t('bell')}</h2></header><div className="body stack" style={{ gap: 4 }}>
          <Switch label={t('showAlerts')} tour="profile-show-alerts" on={!me.hide.includes('alert')} onChange={(on) => save({ hide: on ? me.hide.filter((x) => x !== 'alert') : [...me.hide, 'alert'] })} />
          {me.permissions.includes('system.read') && <Switch label={t('showSystem')} tour="profile-show-system" on={!me.hide.includes('system')} onChange={(on) => save({ hide: on ? me.hide.filter((x) => x !== 'system') : [...me.hide, 'system'] })} />}</div></div>
        <div className="card"><header><h2>{t('sessions')}</h2></header><div className="body"><Sessions key={version} path="/me/sessions" /></div></div>
        {me.permissions.includes('logs.read') && <div className="card"><header><h2>{t('apps2')}</h2></header><div className="body"><ConnectedApps /></div></div>}
      </div>
      {open === 'password' && <ChangePassword onClose={() => setOpen(null)} />}
      {open === 'on' && <TwoStep onClose={() => { setOpen(null); reload() }} />}
      {open === 'off' && <TwoStepOff onClose={() => { setOpen(null); reload() }} />}
      {out && <Confirm text={t('signOutAllText')} yes={t('signOutAll')} onYes={() => act.run(async () => { await send('POST', '/me/sign-out-everywhere'); setVersion((x) => x + 1); toast(t('signOutAllDone')) })} onClose={() => setOut(false)} />}
      {unlink && <Confirm text={tf('unlinkText', { name: unlink.name })} yes={t('unlink')} onYes={() => act.run(async () => { await send('DELETE', `/me/links/${unlink.id}`); reload() })} onClose={() => setUnlink(null)} />}
    </div>
  )
}

function ChangePassword({ onClose }: { onClose: () => void }) {
  const [now, setNow] = useState(''), [a, setA] = useState(''), [b, setB] = useState(''), [done, setDone] = useState(false), act = useAct(), toast = useToast()
  const { minPassword: min } = useMe(), short = a.length > 0 && a.length < min, differs = b.length > 0 && a !== b
  const save = async (close: () => void) => { if (await act.run(() => send('POST', '/me/password', { current: now, password: a }))) { setDone(true); toast(t('passwordChanged')); close() } }
  return (
    <Drawer title={t('changePassword')} dirty={!done && !!(now || a)} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="password-save" disabled={act.busy || !now || a.length < min || a !== b} onClick={() => save(close)}>{t('save')}</button></>}>
      {act.err && <Err e={act.err} />}<p className="soft">{t('changePasswordText')}</p>
      <Field label={t('passwordNow')}>{(id) => <Pass id={id} value={now} set={setNow} auto />}</Field>
      <Field label={t('passwordNew')} tip={tf('adminPasswordShort', { n: min })} error={short ? tf('adminPasswordShort', { n: min }) : undefined}>{(id) => <Pass id={id} value={a} set={setA} fresh />}</Field>
      <Field label={t('passwordAgain')} error={differs ? t('passwordDiffers') : undefined}>{(id) => <Pass id={id} value={b} set={setB} fresh />}</Field>
    </Drawer>
  )
}

/** Üç adım: parola, uygulamaya ekleme ve ilk kod, kurtarma kodları. */
export function TwoStep({ onClose }: { onClose: () => void }) {
  const [pw, setPw] = useState(''), [key, setKey] = useState<{ secret: string; uri: string }>(), [code, setCode] = useState(''), [codes, setCodes] = useState<string[]>(), act = useAct()
  const start = () => act.run(async () => setKey(await send<{ secret: string; uri: string }>('POST', '/me/two-step', { password: pw })))
  const confirm = () => act.run(async () => setCodes((await send<{ codes: string[] }>('POST', '/me/two-step/confirm', { code })).codes))
  const img = () => { const q = qrcode(0, 'M'); q.addData(key!.uri); q.make(); return q.createDataURL(5, 20) }
  return (
    <Drawer title={t('twoStep')} onClose={onClose} footer={(close) => codes ? <button className="btn primary" onClick={close}>{t('codesSaved')}</button> : <><button className="btn" onClick={close}>{t('cancel')}</button>{key ? <button className="btn primary" data-tour="two-step-confirm" disabled={act.busy || code.trim().length < 6} onClick={confirm}>{t('turnOn')}</button> : <button className="btn primary" data-tour="two-step-next" disabled={act.busy || !pw} onClick={start}>{t('next')}</button>}</>}>
      {act.err && <Err e={act.err} />}
      {codes ? <><h3>{t('recoveryTitle')}</h3><p className="soft">{t('recoveryText')}</p><Code text={codes.join('\n')} tour="two-step-copy-codes" /></>
        : key ? <><p className="soft">{t('scanText')}</p><img className="qr" src={img()} alt={t('qrAlt')} width={220} height={220} /><Field label={t('scanManual')}>{() => <Code text={key.secret.replace(/(.{4})(?=.)/g, '$1 ')} />}</Field>
          <Field label={t('otp')}>{(id) => <input id={id} className="input mono code" data-tour="two-step-code" autoFocus inputMode="numeric" autoComplete="one-time-code" maxLength={7} value={code} onChange={(e) => setCode(e.target.value)} />}</Field></>
          : <><p className="soft">{t('twoStepIntro')}</p><Field label={t('passwordNow')}>{(id) => <Pass id={id} value={pw} set={setPw} auto />}</Field></>}
    </Drawer>
  )
}
function TwoStepOff({ onClose }: { onClose: () => void }) {
  const [pw, setPw] = useState(''), act = useAct()
  return <Drawer title={t('twoStepOff')} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn danger" data-tour-act="never" disabled={act.busy || !pw} onClick={async () => { if (await act.run(() => send('POST', '/me/two-step/off', { password: pw }))) close() }}>{t('turnOff')}</button></>}>{act.err && <Err e={act.err} />}<p className="soft row"><Icon n="info" />{t('twoStepOffText')}</p><Field label={t('passwordNow')}>{(id) => <Pass id={id} value={pw} set={setPw} auto />}</Field></Drawer>
}
