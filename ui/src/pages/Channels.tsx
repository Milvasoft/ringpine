import { useState } from 'react'
import { ago, t, tErr, tf, type Key } from '../i18n'
import { useApi, useProjects } from '../lib'
import { send, useAct, useCan } from '../me'
import { Bar, Confirm, Drawer, Empty, Err, Field, Head, Icon, ProjectTag, Select, Switch, useToast } from '../ui'
import { ProjectField } from './Places'

export const KINDS = { email: 'E-mail', slack: 'Slack', teams: 'Microsoft Teams', gchat: 'Google Chat', telegram: 'Telegram', pagerduty: 'PagerDuty', discord: 'Discord', mattermost: 'Mattermost', ntfy: 'ntfy', crewhall: 'Crewhall', notifike: 'Notifike', webhook: 'Webhook' } as const
type Kind = keyof typeof KINDS
interface C { mine: boolean; project: string | null; via: string; to: string; template: string; headers: string; body: string; id: string; name: string; kind: Kind; enabled: boolean; target: string; hint: string; hasSecret: boolean; host: string; port: number; userName: string; from: string; security: string; last: { time: string; error: string } | null; rules: number }
const REGIONS = [{ value: '', label: 'US (events.pagerduty.com)' }, { value: 'eu', label: 'EU (events.eu.pagerduty.com)' }]
/** Kendi biçimini isteyen yaygın hizmetler; seçilince başlık ve gövde dolar, sonra değiştirilebilir. */
const ALL = '{{title}}\\n{{text}}\\n{{url}}'
const FORMATS: Record<string, { name: string; url: string; headers?: string; body: string }> = {
  gotify: { name: 'Gotify', url: 'https://gotify.example.com/message', headers: 'X-Gotify-Key: ', body: '{\n  "title": "{{title}}",\n  "message": "{{text}}\\n{{url}}",\n  "priority": 5\n}' },
  pushover: { name: 'Pushover', url: 'https://api.pushover.net/1/messages.json', body: '{\n  "token": "APP_TOKEN",\n  "user": "USER_KEY",\n  "title": "{{title}}",\n  "message": "{{text}}\\n{{url}}"\n}' },
  rocketchat: { name: 'Rocket.Chat', url: 'https://chat.example.com/hooks/…', body: `{\n  "text": "${ALL}"\n}` },
  webex: { name: 'Webex', url: 'https://webexapis.com/v1/webhooks/incoming/…', body: `{\n  "text": "${ALL}"\n}` },
  feishu: { name: 'Feishu / Lark', url: 'https://open.feishu.cn/open-apis/bot/v2/hook/…', body: `{\n  "msg_type": "text",\n  "content": { "text": "${ALL}" }\n}` },
  dingtalk: { name: 'DingTalk', url: 'https://oapi.dingtalk.com/robot/send?access_token=…', body: `{\n  "msgtype": "text",\n  "text": { "content": "${ALL}" }\n}` },
  wecom: { name: 'WeCom', url: 'https://qyapi.weixin.qq.com/cgi-bin/webhook/send?key=…', body: `{\n  "msgtype": "text",\n  "text": { "content": "${ALL}" }\n}` },
}
const SLOTS = ['title', 'text', 'url', 'ack', 'status', 'severity', 'kind', 'rule', 'project', 'service', 'env', 'host', 'id', 'time']
const VIAS = ['email', 'sms', 'push', 'whatsapp']
/** Projenin kanalı yalnızca o projede seçilebilir. */
export const useFits = () => { const { many } = useProjects(); return <T extends { project?: string | null }>(list: T[], project: string | null) => list.filter((c) => !many || !c.project || c.project === project) }
export const kindName = (k: Kind) => (k === 'email' ? t('email') : KINDS[k])

export function Channels() {
  const r = useApi<C[]>('/channels'), [edit, setEdit] = useState<C | 'new' | null>(null), rows = r.data?.filter((c) => c.mine) // başkasının yönettiği kanal burada görünmez
  return <>
    <Head title={t('channels')} tip={t('channelsTip')}><button className="btn primary" data-tour="channel-new" aria-haspopup="dialog" onClick={() => setEdit('new')}><Icon n="plus" />{t('newChannel')}</button></Head>
    {r.error && <Err e={r.error} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{rows && (rows.length ? <div className="scroll"><table><thead><tr><th>{t('name')}</th><th>{t('address')}</th><th>{t('lastSent')}</th><th className="num">{t('rulesUsing')}</th></tr></thead><tbody>{rows.map((c) => <tr key={c.id} className="open" onClick={() => setEdit(c)}><td className="nowrap"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(c) }}>{c.name}</button> <span className="tag">{kindName(c.kind)}</span>{c.project && <> <ProjectTag id={c.project} /></>}{!c.enabled && <span className="tag" style={{ marginLeft: 6 }}>{t('switchedOff')}</span>}</td><td className="soft any">{c.kind === 'pagerduty' ? REGIONS.find((x) => x.value === c.target)?.label ?? c.target : c.kind === 'notifike' ? `${t(`notifyVia.${c.via}` as Key)}: ${c.via === 'push' ? c.target : c.to}` : c.target || c.hint}</td><td className={c.last?.error ? 'err any' : 'soft nowrap'}>{c.last ? `${ago(c.last.time)}${c.last.error ? `: ${c.last.error}` : ''}` : t('never')}</td><td className="num">{c.rules}</td></tr>)}</tbody></table></div> : <Empty title={t('noChannels')} text={t('noChannelsText')} />)}</div>
    {edit && <Form c={edit === 'new' ? null : edit} onSaved={r.reload} onClose={() => setEdit(null)} />}
  </>
}

function Form({ c, onSaved, onClose }: { c: C | null; onSaved: () => void; onClose: () => void }) {
  const can = useCan(), { all: own, many } = useProjects(), first = { kind: c?.kind ?? ('email' as Kind), name: c?.name ?? '', enabled: c?.enabled ?? true, target: c?.target ?? '', host: c?.host ?? '', port: String(c?.port || 587), userName: c?.userName ?? '', from: c?.from ?? '', security: c?.security ?? 'starttls', via: c?.via || 'email', to: c?.to ?? '', template: c?.template ?? '', headers: c?.headers ?? '', body: c?.body ?? '', project: c ? c.project ?? '' : can('settings.manage') ? '' : new URLSearchParams(location.search).get('project') || own[0]?.id || 'default' }
  const [v, setV] = useState(first), [format, setFormat] = useState(c?.body ? 'own' : ''), [secret, setSecret] = useState(''), [done, setDone] = useState(false), [del, setDel] = useState(false), [tested, setTested] = useState<{ ok: boolean; text: string }>(), act = useAct(), toast = useToast()
  const k = v.kind, dirty = !done && (JSON.stringify(v) !== JSON.stringify(first) || !!secret), set = (x: Partial<typeof v>) => { setV({ ...v, ...x }); setTested(undefined) }
  const body = () => ({ ...v, port: Number(v.port) || 0, secret: secret || null, project: v.project || null, body: format ? v.body : '' }), query = c ? `?id=${c.id}` : ''
  const save = async (close: () => void) => { if (await act.run(() => (c ? send('PUT', `/channels/${c.id}`, body()) : send('POST', '/channels', body())))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const test = () => act.run(async () => { setTested(undefined); const { error } = await send<{ error: string }>('POST', '/channels/test' + query, body()); setTested({ ok: !error, text: error ? `${t('testFailed')} ${tErr({ message: error })}` : t('channelTestOk') }) })
  const ready = v.name.trim() && (k === 'email' ? v.target.trim() && v.host.trim() && v.from.trim() : k === 'telegram' ? v.target.trim() && (secret || c?.hasSecret) : k === 'pagerduty' ? secret || c?.hasSecret : k === 'notifike' ? v.target.trim() && v.to.trim() && (secret || c?.hasSecret) && (v.via !== 'whatsapp' || v.template.trim()) : (v.target.trim() || c) && (k !== 'webhook' || !format || v.body.trim()))
  const secretInput = (label: Key, tour: string, tip?: Key) => <Field label={t(label)} tip={tip && t(tip)}>{(id) => <input id={id} className="input mono" type="password" data-tour={tour} autoComplete="new-password" placeholder={c?.hasSecret ? t('secretKeep') : ''} value={secret} onChange={(e) => { setSecret(e.target.value); setTested(undefined) }} />}</Field>
  const text = (f: 'name' | 'target' | 'host' | 'port' | 'userName' | 'from' | 'to' | 'template', label: Key, tour: string, hint = '', tip?: Key) => <Field label={t(label)} tip={tip && t(tip)}>{(id) => <input id={id} className="input" data-tour={tour} autoComplete="off" spellCheck={false} inputMode={f === 'port' ? 'numeric' : undefined} placeholder={hint} value={v[f]} onChange={(e) => set({ [f]: f === 'port' ? e.target.value.replace(/\D/g, '').slice(0, 5) : e.target.value })} />}</Field>
  let shut = () => {}
  return (
    <Drawer title={c ? c.name : t('newChannel')} dirty={dirty} onClose={onClose} actions={c && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
      footer={(close) => { shut = close; return <><button className="btn" data-tour="channel-test" data-tour-act="never" disabled={act.busy || !ready} onClick={test}>{t('sendTest')}</button><span className="grow" /><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="channel-save" disabled={act.busy || !ready || (!!c && !dirty)} onClick={() => save(close)}>{t('save')}</button></> }}>
      <div className="stack" data-tour-scope="channel-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}{tested && <p className={'note' + (tested.ok ? '' : ' bad')} role="status">{tested.text}</p>}
        {!c && <Field label={t('channelKind')}>{(id) => <Select id={id} label={t('channelKind')} tour="channel-kind" width="100%" value={k} onChange={(x) => { setSecret(''); setFormat(''); setV({ ...first, name: v.name, project: v.project, kind: x as Kind }); setTested(undefined) }} options={(Object.keys(KINDS) as Kind[]).map((x) => ({ value: x, label: kindName(x) }))} />}</Field>}
        {text('name', 'name', 'channel-name', k === 'email' ? 'ops' : '#ops')}
        {k === 'email' && <>{text('target', 'recipients', 'channel-recipients', 'ops@example.com, dev@example.com', 'recipientsTip')}{text('from', 'sender', 'channel-from', 'logs@example.com')}
          <div className="pair">{text('host', 'smtpHost', 'channel-host', 'smtp.example.com')}{text('port', 'smtpPort', 'channel-port')}</div>
          <Field label={t('smtpSecurity')}>{(id) => <Select id={id} label={t('smtpSecurity')} tour="channel-security" width="100%" value={v.security} onChange={(security) => set({ security, port: v.port === '587' || v.port === '465' || v.port === '25' ? { ssl: '465', starttls: '587', none: '25' }[security]! : v.port })} options={[{ value: 'starttls', label: 'STARTTLS' }, { value: 'ssl', label: 'SSL/TLS' }, { value: 'none', label: t('smtpNone') }]} />}</Field>
          {text('userName', 'smtpUser', 'channel-user', '', 'smtpUserTip')}{v.userName && secretInput('smtpPassword', 'channel-secret')}</>}
        {k === 'telegram' && <>{secretInput('botToken', 'channel-secret', 'botTokenTip')}{text('target', 'chatId', 'channel-target', '-1001234567890', 'chatIdTip')}</>}
        {k === 'pagerduty' && <>{secretInput('notifyRoutingKey', 'channel-secret', 'hook.pagerduty')}<Field label={t('notifyRegion')} tip={t('notifyRegionTip')}>{(id) => <Select id={id} free label={t('notifyRegion')} tour="channel-region" width="100%" value={v.target} onChange={(target) => set({ target })} options={REGIONS} />}</Field></>}
        {k !== 'email' && k !== 'telegram' && k !== 'pagerduty' && k !== 'notifike' && text('target', k === 'ntfy' ? 'notifyTopic' : 'webhookUrl', 'channel-target', c ? tf('urlKeep', { host: c.hint }) : FORMATS[format]?.url ?? 'https://…', `hook.${k}` as Key)}
        {k === 'ntfy' && secretInput('notifyNtfyToken', 'channel-secret', 'notifyNtfyTokenTip')}
        {k === 'notifike' && <>{text('target', 'notifyAddress', 'channel-target', 'https://api.notifike.example.com', 'notifyAddressTip')}{secretInput('notifyApiKey', 'channel-secret', 'notifyApiKeyTip')}
          <Field label={t('notifyVia')}>{(id) => <Select id={id} label={t('notifyVia')} tour="channel-via" width="100%" value={v.via} onChange={(via) => set({ via, to: v.via === 'sms' && via === 'whatsapp' || v.via === 'whatsapp' && via === 'sms' ? v.to : '' })} options={VIAS.map((x) => ({ value: x, label: t(`notifyVia.${x}` as Key) }))} />}</Field>
          {v.via === 'email' ? text('to', 'recipients', 'channel-recipients', 'ops@example.com, dev@example.com', 'recipientsTip') : v.via === 'push' ? text('to', 'notifyTokens', 'channel-recipients', '', 'notifyTokensTip') : text('to', 'notifyPhones', 'channel-recipients', '+905551112233', 'notifyPhonesTip')}
          <Field label={t('notifyTemplate')} tip={tf(v.via === 'whatsapp' ? 'notifyTemplateNeed' : 'notifyTemplateTip', { list: SLOTS.join(', ') })}>{(id) => <input id={id} className="input mono" data-tour="channel-template" autoComplete="off" spellCheck={false} maxLength={100} placeholder="ringpine-alert" value={v.template} onChange={(e) => set({ template: e.target.value })} />}</Field></>}
        {k === 'webhook' && <><Field label={t('channelFormat')}>{(id) => <Select id={id} label={t('channelFormat')} tour="channel-format" width="100%" value={format} onChange={(x) => { setFormat(x); const f = FORMATS[x]; if (f) set({ body: f.body, headers: f.headers ?? v.headers }) }} options={[{ value: '', label: t('channelFormatReady') }, { value: 'own', label: t('channelFormatOwn') }, ...Object.entries(FORMATS).map(([value, f]) => ({ value, label: f.name }))]} />}</Field>
          {format && <Field label={t('channelBody')} tip={tf('channelBodyTip', { list: SLOTS.map((x) => `{{${x}}}`).join(' ') })}>{(id) => <textarea id={id} className="input mono" rows={8} data-tour="channel-body" autoComplete="off" spellCheck={false} maxLength={10000} value={v.body} onChange={(e) => set({ body: e.target.value })} />}</Field>}
          <Field label={t('monHeaders')} tip={t('monHeadersTip')}>{(id) => <textarea id={id} className="input mono" rows={2} data-tour="channel-headers" autoComplete="off" spellCheck={false} maxLength={8000} placeholder="Authorization: Bearer …" value={v.headers} onChange={(e) => set({ headers: e.target.value })} />}</Field>
          {secretInput('signKey', 'channel-secret', 'signKeyTip')}</>}
        {c ? c.project && many && <p className="soft">{t('project')}: <ProjectTag id={c.project} /></p> : <ProjectField tour="channel-project" tip={t('channelProjectTip')} value={v.project} onChange={(project) => set({ project })} all={can('settings.manage')} />}
        {!can('settings.manage') && <p className="note">{t('channelInner')}</p>}
        <Switch label={t('enabled')} tour="channel-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} /></div>
      {del && <Confirm text={tf('deleteChannel', { name: c!.name, n: c!.rules })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/channels/${c!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
    </Drawer>
  )
}
