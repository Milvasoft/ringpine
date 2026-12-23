import { useEffect, useState } from 'react'
import { t, tf, unit, when } from '../i18n'
import { useApi } from '../lib'
import { roleName, send, useAct, useCan } from '../me'
import { Bar, Checks, Err, Field, Head, Select, Switch, useToast } from '../ui'

interface S { secondStep: '' | 'everyone' | 'roles'; roles: string[]; minPassword: number; sessionHours: number; networks: string[]; off: boolean; ip: string; proxied: boolean; without: number; forward: boolean; forwardHost: string; hasForwardSecret: boolean; forwardSent: string | null; forwardError: string }
const HOURS = [1, 4, 8, 12, 24, 72, 168, 336]

export function Security() {
  const r = useApi<S>('/settings/security'), can = useCan(), roles = useApi<{ roles: { id: string; name: string }[] }>(can('users.manage') ? '/roles' : null), toast = useToast(), act = useAct(), test = useAct()
  const [v, setV] = useState<S>(), [min, setMin] = useState(''), [nets, setNets] = useState(''), [url, setUrl] = useState(''), [secret, setSecret] = useState(''), [tested, setTested] = useState<string>()
  const reset = (d: S) => { setV(d); setMin(String(d.minPassword)); setNets(d.networks.join('\n')); setUrl(''); setSecret(''); setTested(undefined) }
  useEffect(() => { if (r.data) reset(r.data) }, [r.data])
  const set = (x: Partial<S>) => setV({ ...v!, ...x }), list = nets.split(/[\s,;]+/).filter(Boolean), length = Number(min), badLength = !(Number.isInteger(length) && length >= 10 && length <= 128)
  const body = () => ({ secondStep: v!.secondStep, roles: v!.roles, minPassword: length, sessionHours: v!.sessionHours, networks: list, forward: v!.forward, forwardUrl: url.trim() || null, forwardSecret: secret.trim() || null })
  const d = r.data, same = v && d && v.secondStep === d.secondStep && (v.secondStep !== 'roles' || v.roles.join() === d.roles.join()) && length === d.minPassword && v.sessionHours === d.sessionHours && list.join() === d.networks.join() && v.forward === d.forward && !url.trim() && !secret.trim()
  const missing = !v || badLength || (v.secondStep === 'roles' && !v.roles.length) || (v.forward && !d?.forward && !url.trim())
  const save = () => act.run(async () => { await send('PUT', '/settings/security', body()); toast(t('saved')); r.reload() })
  const names = roles.data?.roles ?? d?.roles.map((id) => ({ id, name: id })) ?? []
  return <>
    <Head title={t('adminSecurity')} tip={t('adminSecurityTip')}><button className="btn primary" data-tour="security-save" disabled={act.busy || missing || !!same} onClick={save}>{t('save')}</button></Head>
    {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} />}
    {v?.off && <p className="note warn">{t('adminPolicyOff')}</p>}
    {!v ? <Bar on={r.loading} /> : <div className="half" data-tour-scope="security-form">
      <div className="card"><header><h2>{t('signingIn')}</h2></header><div className="body stack">
        <Field label={t('adminSecond')} tip={t('adminSecondTip')}>{(id) => <Select id={id} label={t('adminSecond')} tour="security-second-step" width="100%" value={v.secondStep} onChange={(x) => set({ secondStep: x as S['secondStep'] })} options={[{ value: '', label: t('adminSecondNone') }, { value: 'everyone', label: t('adminSecondAll') }, { value: 'roles', label: t('adminSecondRoles') }]} />}</Field>
        {v.secondStep === 'roles' && <Checks label={t('roles')} tour="security-roles" value={v.roles} onChange={(x) => set({ roles: x })} items={names.map((x) => ({ id: x.id, label: roleName(x) }))} />}
        {v.secondStep !== '' && v.without > 0 && <p className="note">{tf('adminWithout', { n: v.without })}</p>}
        <Field label={t('adminMinPassword')} tip={t('adminMinPasswordTip')} error={min && badLength ? t('err.password_length') : undefined}>{(id) => <input id={id} className="input" data-tour="security-password-length" inputMode="numeric" autoComplete="off" maxLength={3} value={min} onChange={(e) => setMin(e.target.value.replace(/\D/g, ''))} />}</Field>
        <Field label={t('adminSession')} tip={t('adminSessionTip')}>{(id) => <Select id={id} label={t('adminSession')} tour="security-session" width="100%" value={String(v.sessionHours)} onChange={(x) => set({ sessionHours: Number(x) })} options={[...new Set([...HOURS, v.sessionHours])].sort((a, b) => a - b).map((h) => ({ value: String(h), label: h % 24 ? unit(h, 'hour') : unit(h / 24, 'day') }))} />}</Field></div></div>
      <div className="card"><header><h2>{t('adminNetworks')}</h2></header><div className="body stack">
        <Field label={t('adminNetworksList')} tip={t('adminNetworksTip')}>{(id) => <textarea id={id} className="input mono" rows={5} data-tour="security-networks" spellCheck={false} autoComplete="off" placeholder={'10.0.0.0/8\n2001:db8::/32'} value={nets} onChange={(e) => setNets(e.target.value)} />}</Field>
        <p className="soft">{tf('adminYourAddress', { ip: v.ip || '–' })}{v.ip && !list.includes(v.ip) && <> <button className="link" onClick={() => setNets([...list, v.ip].join('\n'))}>{t('adminAddAddress')}</button></>}</p>
        {v.proxied && <p className="note warn">{t('adminProxied')}</p>}</div></div>
      <div className="card"><header><h2>{t('adminForward')}</h2></header><div className="body stack">
        {test.err && <Err e={test.err} />}{tested !== undefined && <p className={'note' + (tested ? ' bad' : '')} role="status">{tested ? `${t('testFailed')} ${tested}` : t('adminForwardOk')}</p>}
        <Switch label={t('adminForwardOn')} tip={t('adminForwardTip')} tour="security-forward" on={v.forward} onChange={(forward) => set({ forward })} />
        {v.forward && <><Field label={t('address')} tip={t('adminForwardUrlTip')}>{(id) => <input id={id} className="input mono" type="url" data-tour="security-forward-url" autoComplete="off" spellCheck={false} placeholder={d?.forward ? `${d.forwardHost} · ${t('secretKeep')}` : 'https://siem.example.com/hook'} value={url} onChange={(e) => setUrl(e.target.value)} />}</Field>
          <Field label={t('adminForwardSecret')} tip={t('adminForwardSecretTip')}>{(id) => <input id={id} className="input mono" type="password" data-tour="security-forward-secret" autoComplete="new-password" placeholder={d?.hasForwardSecret ? t('secretKeep') : ''} value={secret} onChange={(e) => setSecret(e.target.value)} />}</Field></>}
        {d?.forward && <div className="row"><p className={'grow ' + (d.forwardError ? 'err' : 'soft')}>{d.forwardError ? tf('adminForwardError', { error: d.forwardError }) : d.forwardSent ? tf('adminForwardSent', { time: when(d.forwardSent) }) : t('adminForwardNone')}</p><button className="btn small" data-tour="security-forward-test" disabled={test.busy || !same} onClick={() => test.run(async () => { setTested(undefined); setTested((await send<{ error: string }>('POST', '/settings/security/forward-test')).error) })}>{t('test')}</button></div>}</div></div>
    </div>}
  </>
}
