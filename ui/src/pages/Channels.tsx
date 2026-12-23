import { useState } from 'react'
import { ago, t, tErr, tf, type Key } from '../i18n'
import { useApi } from '../lib'
import { send, useAct } from '../me'
import { Bar, Confirm, Drawer, Empty, Err, Field, Head, Icon, Select, Switch, useToast } from '../ui'

export const KINDS = { email: 'E-mail', slack: 'Slack', teams: 'Microsoft Teams', gchat: 'Google Chat', telegram: 'Telegram', pagerduty: 'PagerDuty', discord: 'Discord', mattermost: 'Mattermost', ntfy: 'ntfy', webhook: 'Webhook' } as const
type Kind = keyof typeof KINDS
interface C { id: string; name: string; kind: Kind; enabled: boolean; target: string; hint: string; hasSecret: boolean; host: string; port: number; userName: string; from: string; security: string; last: { time: string; error: string } | null; rules: number }
const REGIONS = [{ value: '', label: 'US (events.pagerduty.com)' }, { value: 'eu', label: 'EU (events.eu.pagerduty.com)' }]
export const kindName = (k: Kind) => (k === 'email' ? t('email') : KINDS[k])

export function Channels() {
  const r = useApi<C[]>('/channels'), [edit, setEdit] = useState<C | 'new' | null>(null)
  return <>
    <Head title={t('channels')} tip={t('channelsTip')}><button className="btn primary" data-tour="channel-new" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" />{t('newChannel')}</button></Head>
    {r.error && <Err e={r.error} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('name')}</th><th>{t('address')}</th><th>{t('lastSent')}</th><th className="num">{t('rulesUsing')}</th></tr></thead><tbody>{r.data.map((c) => <tr key={c.id} className="open" onClick={() => setEdit(c)}><td className="nowrap"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(c) }}>{c.name}</button> <span className="tag">{kindName(c.kind)}</span>{!c.enabled && <span className="tag" style={{ marginLeft: 6 }}>{t('switchedOff')}</span>}</td><td className="soft any">{c.kind === 'pagerduty' ? REGIONS.find((x) => x.value === c.target)?.label ?? c.target : c.target || c.hint}</td><td className={c.last?.error ? 'err any' : 'soft nowrap'}>{c.last ? `${ago(c.last.time)}${c.last.error ? `: ${c.last.error}` : ''}` : t('never')}</td><td className="num">{c.rules}</td></tr>)}</tbody></table></div> : <Empty title={t('noChannels')} text={t('noChannelsText')} />)}</div>
    {edit && <Form c={edit === 'new' ? null : edit} onSaved={r.reload} onClose={() => setEdit(null)} />}
  </>
}

function Form({ c, onSaved, onClose }: { c: C | null; onSaved: () => void; onClose: () => void }) {
  const first = { kind: c?.kind ?? ('email' as Kind), name: c?.name ?? '', enabled: c?.enabled ?? true, target: c?.target ?? '', host: c?.host ?? '', port: String(c?.port || 587), userName: c?.userName ?? '', from: c?.from ?? '', security: c?.security ?? 'starttls' }
  const [v, setV] = useState(first), [secret, setSecret] = useState(''), [done, setDone] = useState(false), [del, setDel] = useState(false), [tested, setTested] = useState<{ ok: boolean; text: string }>(), act = useAct(), toast = useToast()
  const k = v.kind, dirty = !done && (JSON.stringify(v) !== JSON.stringify(first) || !!secret), set = (x: Partial<typeof v>) => { setV({ ...v, ...x }); setTested(undefined) }
  const body = () => ({ ...v, port: Number(v.port) || 0, secret: secret || null }), query = c ? `?id=${c.id}` : ''
  const save = async (close: () => void) => { if (await act.run(() => (c ? send('PUT', `/channels/${c.id}`, body()) : send('POST', '/channels', body())))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const test = () => act.run(async () => { setTested(undefined); const { error } = await send<{ error: string }>('POST', '/channels/test' + query, body()); setTested({ ok: !error, text: error ? `${t('testFailed')} ${tErr({ message: error })}` : t('channelTestOk') }) })
  const ready = v.name.trim() && (k === 'email' ? v.target.trim() && v.host.trim() && v.from.trim() : k === 'telegram' ? v.target.trim() && (secret || c?.hasSecret) : k === 'pagerduty' ? secret || c?.hasSecret : v.target.trim() || c)
  const secretInput = (label: Key, tour: string, tip?: Key) => <Field label={t(label)} tip={tip && t(tip)}>{(id) => <input id={id} className="input mono" type="password" data-tour={tour} autoComplete="new-password" placeholder={c?.hasSecret ? t('secretKeep') : ''} value={secret} onChange={(e) => { setSecret(e.target.value); setTested(undefined) }} />}</Field>
  const text = (f: 'name' | 'target' | 'host' | 'port' | 'userName' | 'from', label: Key, tour: string, hint = '', tip?: Key) => <Field label={t(label)} tip={tip && t(tip)}>{(id) => <input id={id} className="input" data-tour={tour} autoComplete="off" spellCheck={false} inputMode={f === 'port' ? 'numeric' : undefined} placeholder={hint} value={v[f]} onChange={(e) => set({ [f]: f === 'port' ? e.target.value.replace(/\D/g, '').slice(0, 5) : e.target.value })} />}</Field>
  let shut = () => {}
  return (
    <Drawer title={c ? c.name : t('newChannel')} dirty={dirty} onClose={onClose} actions={c && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" data-tour="channel-test" data-tour-act="never" disabled={act.busy || !ready} onClick={test}>{t('sendTest')}</button><span className="grow" /><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="channel-save" disabled={act.busy || !ready || (!!c && !dirty)} onClick={() => save(close)}>{t('save')}</button></> }}>
      <div className="stack" data-tour-scope="channel-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}{tested && <p className={'note' + (tested.ok ? '' : ' bad')} role="status">{tested.text}</p>}
        {!c && <Field label={t('channelKind')}>{(id) => <Select id={id} label={t('channelKind')} tour="channel-kind" width="100%" value={k} onChange={(x) => { setSecret(''); setV({ ...first, name: v.name, kind: x as Kind }); setTested(undefined) }} options={(Object.keys(KINDS) as Kind[]).map((x) => ({ value: x, label: kindName(x) }))} />}</Field>}
        {text('name', 'name', 'channel-name', k === 'email' ? 'ops' : '#ops')}
        {k === 'email' && <>{text('target', 'recipients', 'channel-recipients', 'ops@example.com, dev@example.com', 'recipientsTip')}{text('from', 'sender', 'channel-from', 'logs@example.com')}
          <div className="pair">{text('host', 'smtpHost', 'channel-host', 'smtp.example.com')}{text('port', 'smtpPort', 'channel-port')}</div>
          <Field label={t('smtpSecurity')}>{(id) => <Select id={id} label={t('smtpSecurity')} tour="channel-security" width="100%" value={v.security} onChange={(security) => set({ security, port: v.port === '587' || v.port === '465' || v.port === '25' ? { ssl: '465', starttls: '587', none: '25' }[security]! : v.port })} options={[{ value: 'starttls', label: 'STARTTLS' }, { value: 'ssl', label: 'SSL/TLS' }, { value: 'none', label: t('smtpNone') }]} />}</Field>
          {text('userName', 'smtpUser', 'channel-user', '', 'smtpUserTip')}{v.userName && secretInput('smtpPassword', 'channel-secret')}</>}
        {k === 'telegram' && <>{secretInput('botToken', 'channel-secret', 'botTokenTip')}{text('target', 'chatId', 'channel-target', '-1001234567890', 'chatIdTip')}</>}
        {k === 'pagerduty' && <>{secretInput('notifyRoutingKey', 'channel-secret', 'hook.pagerduty')}<Field label={t('notifyRegion')} tip={t('notifyRegionTip')}>{(id) => <Select id={id} free label={t('notifyRegion')} tour="channel-region" width="100%" value={v.target} onChange={(target) => set({ target })} options={REGIONS} />}</Field></>}
        {k !== 'email' && k !== 'telegram' && k !== 'pagerduty' && text('target', k === 'ntfy' ? 'notifyTopic' : 'webhookUrl', 'channel-target', c ? tf('urlKeep', { host: c.hint }) : 'https://…', `hook.${k}` as Key)}
        {k === 'ntfy' && secretInput('notifyNtfyToken', 'channel-secret', 'notifyNtfyTokenTip')}
        {k === 'webhook' && secretInput('signKey', 'channel-secret', 'signKeyTip')}
        <Switch label={t('enabled')} tour="channel-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} /></div>
      {del && <Confirm text={tf('deleteChannel', { name: c!.name, n: c!.rules })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/channels/${c!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}
