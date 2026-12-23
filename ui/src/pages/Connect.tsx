import { useState } from 'react'
import { t, when } from '../i18n'
import { useCan } from '../me'
import { api, brand, setParams, useApi, useLocation, type ApiError } from '../lib'
import { mcpSnippets, snippets } from '../snippets'
import { Bar, Code, Confirm, Drawer, Empty, Err, Field, Head, Icon, Select, Tabs, useToast } from '../ui'

interface K { id: string; name: string; scope: string; hint: string; created: string; by?: string; expires?: string; secret?: string }

export function Connect() {
  const { params } = useLocation(), can = useCan(), own = can('keys.manage'), ai = can('ai.use') && can('settings.manage'), tab = ['agents', ...(own ? ['keys'] : []), ...(ai ? ['ai'] : [])].find((x) => x === params.get('tab')) ?? 'send'
  const keys = useApi<K[]>(own ? '/keys' : null), [form, setForm] = useState<'ingest' | 'read' | null>(null)
  const [fresh, setFresh] = useState<K | null>(null)
  return (
    <div className="page">
      <Head title={t('connect')}>{own && <button className="btn primary" data-tour="key-new" aria-haspopup="dialog" onClick={() => setForm(tab === 'agents' ? 'read' : 'ingest')}><Icon n="plus" />{t('newKey')}</button>}</Head>
      <Tabs value={tab} onChange={(id) => setParams({ tab: id === 'send' ? null : id })} items={[{ id: 'send', label: t('sendLogs'), tour: 'connect-tab-send' }, { id: 'agents', label: t('aiAgents'), tour: 'connect-tab-agents' }, ...(own ? [{ id: 'keys', label: t('ingestKeys'), tour: 'connect-tab-keys' }] : []), ...(ai ? [{ id: 'ai', label: t('aiSettings'), tour: 'connect-tab-ai' }] : [])]} />
      {fresh && <div className="note warn stack" role="status" data-tour-state="key-created"><b>{t('keyCreated')}: {fresh.name}</b><span>{t('keyOnce')}</span><Code text={fresh.secret!} tour="key-copy" /></div>}
      {tab === 'send' && <Send secret={fresh?.scope === 'ingest' ? fresh.secret! : 'YOUR_KEY'} />}
      {tab === 'agents' && <Agents secret={fresh?.scope === 'read' ? fresh.secret! : 'YOUR_READ_KEY'} />}
      {tab === 'keys' && <Keys r={keys} />}
      {tab === 'ai' && <Ai />}
      {form && <KeyForm scope={form} onClose={() => setForm(null)} onCreated={(k) => { setFresh(k); keys.reload() }} />}
    </div>
  )
}
function Send({ secret }: { secret: string }) {
  const list = snippets(location.origin, secret, 'checkout'), [id, setId] = useState('dotnet'), s = list.find((x) => x.id === id)!
  return <div className="stack"><div className="row wrap" role="group" aria-label={t('sendLogs')}>{list.map((x) => <button key={x.id} className="btn small" aria-pressed={x.id === id} onClick={() => setId(x.id)}>{x.label}</button>)}</div>{s.install && !brand.published.includes(s.id) && <p className="soft">{t('notPublished')}</p>}{s.install && <Code text={s.install} />}<Code text={s.code} /></div>
}
function Agents({ secret }: { secret: string }) {
  return <div className="stack"><p className="soft">{t('mcpText')}</p>{mcpSnippets(location.origin, secret).map((s) => <div key={s.id} className="stack" style={{ gap: 6 }}><h2>{s.label}</h2><Code text={s.code} /></div>)}</div>
}
function Keys({ r }: { r: ReturnType<typeof useApi<K[]>> }) {
  const [del, setDel] = useState<K | null>(null)
  return <>{r.error && <Err e={r.error} retry={r.reload} />}<div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('keyName')}</th><th>{t('keyUse')}</th><th></th><th>{t('created')}</th><th>{t('expires')}</th><th></th></tr></thead><tbody>{r.data.map((k) => <tr key={k.id}><td><b>{k.name}</b></td><td>{k.scope === 'ingest' ? t('keyIngest') : t('keyRead')}</td><td className="mono soft">{k.hint}</td><td className="soft nowrap">{when(k.created)}{k.by && <div className="faint">{k.by}</div>}</td><td className={'nowrap ' + (k.expires && Date.parse(k.expires) < Date.now() ? 'err' : 'soft')}>{k.expires ? when(k.expires) : t('noEnd')}</td><td className="num"><button className="btn ghost small icon" data-tour-act="never" aria-label={`${t('remove')}: ${k.name}`} onClick={() => setDel(k)}><Icon n="trash" s={14} /></button></td></tr>)}</tbody></table></div> : <Empty title={t('noKeys')} />)}</div>
    {del && <Confirm text={`${del.name}: ${t('keyDelete')}`} yes={t('remove')} onYes={() => api(`/keys/${del.id}`, { method: 'DELETE' }).then(r.reload)} onClose={() => setDel(null)} />}</>
}
function KeyForm({ scope: initial, onClose, onCreated }: { scope: 'ingest' | 'read'; onClose: () => void; onCreated: (k: K) => void }) {
  const [name, setName] = useState(''), [scope, setScope] = useState<string>(initial), [days, setDays] = useState(''), [err, setErr] = useState<ApiError>(), [busy, setBusy] = useState(false), [done, setDone] = useState(false)
  const save = async (close: () => void) => { setBusy(true); try { onCreated(await api<K>('/keys', { method: 'POST', body: { name, scope, days: Number(days) || null } })); setDone(true); close() } catch (e) { setErr(e as ApiError) } finally { setBusy(false) } }
  return (
    <Drawer title={t('newKey')} dirty={!done && !!name} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="key-save" disabled={busy || !name.trim()} onClick={() => save(close)}>{t('create')}</button></>}>
      <div className="stack" data-tour-scope="key-form">{err && <Err e={err} />}
        <Field label={t('keyName')}>{(id) => <input id={id} data-autofocus className="input" data-tour="key-name" maxLength={80} value={name} onChange={(e) => setName(e.target.value)} placeholder="checkout" />}</Field>
        <Field label={t('keyUse')}>{(id) => <Select id={id} label={t('keyUse')} tour="key-scope" width="100%" value={scope} onChange={setScope} options={[{ value: 'ingest', label: t('keyIngest') }, { value: 'read', label: t('keyRead') }]} />}</Field>
        <Field label={t('expires')}>{(id) => <Select id={id} label={t('expires')} tour="key-days" width="100%" value={days} onChange={setDays} options={[{ value: '', label: t('noEnd') }, ...['30', '90', '365'].map((d) => ({ value: d, label: `${d} ${t('days')}` }))]} />}</Field></div>
    </Drawer>
  )
}
function Ai() {
  const r = useApi<{ hasKey: boolean; fromEnvironment: boolean; model: string; hint: string }>('/ai/settings'), toast = useToast()
  const [key, setKey] = useState(''), [model, setModel] = useState<string | null>(null), [err, setErr] = useState<ApiError>()
  if (r.error) return <Err e={r.error} retry={r.reload} />
  if (!r.data) return <Bar on />
  const d = r.data, put = async (body: object) => { setErr(undefined); try { await api('/ai/settings', { method: 'PUT', body }); setKey(''); setModel(null); toast(t('saved')); r.reload() } catch (e) { setErr(e as ApiError) } }
  return (
    <form className="card" data-tour-scope="ai-form" onSubmit={(e) => { e.preventDefault(); put({ key: key.trim() || null, model: model ?? d.model }) }}>
      <div className="body stack"><p className="soft" role="status">{d.fromEnvironment ? t('aiEnv') : d.hasKey ? `${t('aiOn')} ${d.hint}` : t('aiOff')}</p>{err && <Err e={err} />}
        {!d.fromEnvironment && <Field label={t('aiKey')} tip={t('aiKeyTip')}>{(id) => <input id={id} className="input mono" type="password" autoComplete="off" data-tour="ai-key" placeholder={d.hasKey ? t('aiKeep') : 'sk-ant-…'} value={key} onChange={(e) => setKey(e.target.value)} />}</Field>}
        <Field label={t('aiModel')} tip={t('aiRetention')}>{(id) => <input id={id} className="input mono" data-tour="ai-model" value={model ?? d.model} onChange={(e) => setModel(e.target.value)} />}</Field>
        <div className="row" style={{ justifyContent: 'flex-end' }}>{d.hasKey && !d.fromEnvironment && <button type="button" className="btn" data-tour-act="never" onClick={() => put({ key: '', model: d.model })}>{t('aiRemove')}</button>}<button className="btn primary" data-tour="ai-save" disabled={!key.trim() && (model === null || model === d.model)}>{t('save')}</button></div></div>
    </form>
  )
}
