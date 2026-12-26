import { useState } from 'react'
import { bytes, num, sizes, t, tf, when, type Key } from '../i18n'
import { useCan } from '../me'
import { api, brand, setParams, useApi, useLocation, useProjects, type ApiError } from '../lib'
import { GROUPS, PORTS, mcpSnippets, snippets, type Inputs } from '../snippets'
import { Bar, Code, Confirm, Drawer, Empty, Err, Field, Head, Icon, ProjectTag, Segments, Select, Switch, Tabs, useToast } from '../ui'
import { NumField, ProjectField, ServiceField, usePlaces } from './Places'

interface K { id: string; name: string; scope: string; hint: string; created: string; by?: string; expires?: string; secret?: string; project: string | null; projects?: string[]; service: string; perMinute: number; dailyMb: number; bytesToday: number; lines: number; bytes: number }

export function Connect() {
  const { params } = useLocation(), can = useCan(), own = can('keys.manage'), tab = ['agents', ...(own ? ['keys'] : [])].find((x) => x === params.get('tab')) ?? 'send'
  const keys = useApi<K[]>(own ? '/keys' : null), [form, setForm] = useState<'ingest' | 'read' | null>(null)
  const [fresh, setFresh] = useState<K | null>(null)
  return (
    <div className="page">
      <Head title={t('connect')}>{own && <button className="btn primary" data-tour="key-new" aria-haspopup="dialog" onClick={() => setForm(tab === 'agents' ? 'read' : 'ingest')}><Icon n="plus" />{t('newKey')}</button>}</Head>
      <Tabs value={tab} onChange={(id) => setParams({ tab: id === 'send' ? null : id })} items={[{ id: 'send', label: t('sendLogs'), tour: 'connect-tab-send' }, { id: 'agents', label: t('aiAgents'), tour: 'connect-tab-agents' }, ...(own ? [{ id: 'keys', label: t('ingestKeys'), tour: 'connect-tab-keys' }] : [])]} />
      {fresh && <div className="note warn stack" role="status" data-tour-state="key-created"><b>{t('keyCreated')}: {fresh.name}</b><span>{t('keyOnce')}</span><Code text={fresh.secret!} tour="key-copy" /></div>}
      {tab === 'send' && <Send secret={fresh?.scope === 'ingest' ? fresh.secret! : 'YOUR_KEY'} />}
      {tab === 'agents' && <Agents secret={fresh?.scope === 'read' || fresh?.scope === 'control' ? fresh.secret! : 'YOUR_KEY'} />}
      {tab === 'keys' && <Keys r={keys} />}
      {form && <KeyForm scope={form} onClose={() => setForm(null)} onCreated={(k) => { setFresh(k); keys.reload() }} />}
    </div>
  )
}
function Send({ secret }: { secret: string }) {
  const inputs = useApi<Inputs>('/inputs').data, closed = (p?: 'syslog' | 'forward') => !!p && !!inputs && !inputs[p] && !inputs[`${p}Tls`]
  const { params } = useLocation(), group = GROUPS.find((g) => g === params.get('group')) ?? 'libraries', list = snippets(location.origin, secret, 'checkout', inputs).filter((x) => x.group === group), [id, setId] = useState(''), s = list.find((x) => x.id === id) ?? list[0]
  return <div className="stack"><div className="groupbar"><Segments label={t('sendLogs')} tour="connect-group" value={group} onChange={(g) => setParams({ group: g === 'libraries' ? null : g })} items={GROUPS.map((g) => ({ id: g, label: t(`send.${g}`) }))} /></div>{group !== 'libraries' && <p className="soft">{t(`sendText.${group}`)}</p>}<div className="row wrap" role="group" aria-label={t(`send.${group}`)}>{list.map((x) => <button key={x.id} className="btn small" aria-pressed={x.id === s.id} onClick={() => setId(x.id)}>{x.label}</button>)}</div>{s.install && group === 'libraries' && !brand.published.includes(s.id) && <p className="soft">{t('notPublished')}</p>}{closed(s.port) && <p className="note" role="status" data-tour-state="input-port-closed">{tf(inputs!.here ? 'ingest.portClosed' : 'ingest.portElsewhere', { setting: `${brand.envPrefix}_${s.port!.toUpperCase()}_PORT=${PORTS[s.port!]}` })}</p>}{s.install && <Code text={s.install} />}<Code text={s.code} />{s.port && !(s.port === 'forward' && inputs?.forwardKey) && <p className="soft">{t('ingest.noKey')}</p>}</div>
}
function Agents({ secret }: { secret: string }) {
  return <div className="stack"><div className="stack" style={{ gap: 6 }}><h2>{t('appWay')}</h2><p className="soft">{t('appWayText')}</p><Code text={`${location.origin}/mcp`} tour="connect-app-url" /></div><h2>{t('appWithKey')}</h2><p className="soft">{t('mcpText')}</p><p className="soft">{t('mcpControlText')}</p>{mcpSnippets(location.origin, secret).map((s) => <div key={s.id} className="stack" style={{ gap: 6 }}><h2>{s.label}</h2><Code text={s.code} /></div>)}</div>
}
const USE: Record<string, Key> = { ingest: 'keyIngest', read: 'keyRead', control: 'keyControl', config: 'adminKeyConfig' }
const quota = (k: K) => [k.perMinute > 0 && tf('perMinuteN', { n: num(k.perMinute) }), k.dailyMb > 0 && tf('perDayN', { n: bytes(k.dailyMb * 1e6) })].filter(Boolean).join(', ')
function Keys({ r }: { r: ReturnType<typeof useApi<K[]>> }) {
  const [del, setDel] = useState<K | null>(null), [edit, setEdit] = useState<K | null>(null), full = (k: K) => k.dailyMb > 0 && k.bytesToday >= k.dailyMb * 1e6
  return <>{r.error && <Err e={r.error} retry={r.reload} />}<div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('keyName')}</th><th>{t('keyUse')}</th><th className="num">{t('thisMonth')}</th><th className="num">{t('today')}</th><th>{t('created')}</th><th>{t('expires')}</th><th></th></tr></thead><tbody>{r.data.map((k) => <tr key={k.id} className="open" onClick={() => setEdit(k)}><td className="any"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(k) }}>{k.name}</button> {k.project && <ProjectTag id={k.project} />}{k.service && <span className="tag" style={{ marginLeft: 6 }}>{k.service}</span>}<div className="mono faint">{k.hint}</div></td><td>{t(USE[k.scope] ?? 'keyRead')}{quota(k) && <div className="faint">{tf('limitedTo', { v: quota(k) })}</div>}</td>{k.scope === 'ingest' ? <><td className="num nowrap">{bytes(k.bytes)}<div className="faint">{num(k.lines)} {t('lines')}</div></td><td className={'num nowrap' + (full(k) ? ' err' : '')}>{bytes(k.bytesToday)}{full(k) && <div>{t('quotaFull')}</div>}</td></> : <><td /><td /></>}<td className="soft nowrap">{when(k.created)}{k.by && <div className="faint">{k.by}</div>}</td><td className={'nowrap ' + (k.expires && Date.parse(k.expires) < Date.now() ? 'err' : 'soft')}>{k.expires ? when(k.expires) : t('noEnd')}</td><td className="num"><button className="btn ghost small icon" data-tour-act="never" aria-label={`${t('remove')}: ${k.name}`} onClick={(e) => { e.stopPropagation(); setDel(k) }}><Icon n="trash" s={14} /></button></td></tr>)}</tbody></table></div> : <Empty title={t('noKeys')} />)}</div>
    {edit && <KeyForm k={edit} scope={edit.scope as 'ingest'} onClose={() => setEdit(null)} onSaved={r.reload} />}
    {del && <Confirm text={`${del.name}: ${t('keyDelete')}`} yes={t('remove')} onYes={() => api(`/keys/${del.id}`, { method: 'DELETE' }).then(r.reload)} onClose={() => setDel(null)} />}</>
}
function KeyForm({ k, scope: initial, onClose, onCreated, onSaved }: { k?: K; scope: 'ingest' | 'read'; onClose: () => void; onCreated?: (k: K) => void; onSaved?: () => void }) {
  const { all } = useProjects(), here = new URLSearchParams(location.search).get('project') ?? '', toast = useToast()
  const first = { name: k?.name ?? '', scope: k?.scope ?? initial as string, days: '', project: k?.project ?? (initial === 'ingest' ? here || 'default' : here), service: k?.service ?? '', perMinute: k?.perMinute ? String(k.perMinute) : '', dailyMb: k?.dailyMb ? String(k.dailyMb) : '', every: false }
  const [v, setV] = useState(first), [err, setErr] = useState<ApiError>(), [busy, setBusy] = useState(false), [done, setDone] = useState(false), set = (x: Partial<typeof v>) => setV({ ...v, ...x }), places = usePlaces(v.project), ingest = v.scope === 'ingest', dirty = !done && JSON.stringify(v) !== JSON.stringify(first)
  // Hazır projeyi göremeyen kişinin anahtarı gördüğü ilk projeye açılır
  const project = ingest && all.length && !all.some((p) => p.id === (v.project || 'default')) ? all[0].id : v.project
  const save = async (close: () => void) => {
    setBusy(true); setErr(undefined)
    try {
      const body = { name: v.name, scope: v.scope, days: Number(v.days) || null, project: project || null, service: v.service, perMinute: Number(v.perMinute) || 0, dailyMb: Number(v.dailyMb) || 0, projects: ingest && v.every ? ['*'] : null }
      if (k) { await api(`/keys/${k.id}`, { method: 'PUT', body }); toast(t('saved')); onSaved?.() } else onCreated?.(await api<K>('/keys', { method: 'POST', body }))
      setDone(true); close()
    } catch (e) { setErr(e as ApiError) } finally { setBusy(false) }
  }
  return (
    <Drawer title={k ? k.name : t('newKey')} dirty={dirty} onClose={onClose} footer={(close) => <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="key-save" disabled={busy || !v.name.trim() || (!!k && !dirty)} onClick={() => save(close)}>{t(k ? 'save' : 'create')}</button></>}>
      <div className="stack" data-tour-scope="key-form" style={{ gap: 16 }}>{err && <Err e={err} />}
        <Field label={t('keyName')}>{(id) => <input id={id} data-autofocus className="input" data-tour="key-name" autoComplete="off" maxLength={80} value={v.name} onChange={(e) => set({ name: e.target.value })} placeholder="checkout" />}</Field>
        {k ? <><dl className="props"><div><dt>{t('keyUse')}</dt><dd>{t(USE[k.scope] ?? 'keyRead')}</dd></div><div><dt>{t('project')}</dt><dd>{k.project ? all.find((p) => p.id === k.project)?.name ?? k.project : t('allProjects')}{k.projects && <span className="faint"> + {k.projects[0] === '*' ? t('allProjects') : k.projects.map((x) => all.find((p) => p.id === x)?.name ?? x).join(', ')}</span>}</dd></div><div><dt>{t('service')}</dt><dd>{k.service || t('allServices')}</dd></div></dl><p className="faint">{t('keyFixed')}</p></> : <>
          <Field label={t('keyUse')}>{(id) => <Select id={id} label={t('keyUse')} tour="key-scope" width="100%" value={v.scope} onChange={(scope) => set({ scope, project: scope === 'ingest' ? v.project || 'default' : v.project === 'default' ? '' : v.project })} options={[{ value: 'ingest', label: t('keyIngest') }, { value: 'read', label: t('keyRead') }, { value: 'control', label: t('keyControl') }]} />}</Field>
          {v.scope === 'control' ? <p className="note warn">{t('keyControlText')}</p> : <><ProjectField tour="key-project" tip={t(ingest ? 'keyProjectTip' : 'keyProjectReadTip')} all={!ingest} value={project} onChange={(x) => set({ project: x })} />
          {ingest && all.length > 1 && <Switch label={t('keyEvery')} tip={t('keyEveryTip')} tour="key-every-project" on={v.every} onChange={(every) => set({ every })} />}
          <ServiceField tour="key-service" tip={t(ingest ? 'keyServiceTip' : 'keyServiceReadTip')} list={places.services} value={v.service} onChange={(service) => set({ service })} /></>}
          <Field label={t('expires')}>{(id) => <Select id={id} label={t('expires')} tour="key-days" width="100%" value={v.days} onChange={(days) => set({ days })} options={[{ value: '', label: t('noEnd') }, ...['30', '90', '365'].map((d) => ({ value: d, label: `${d} ${t('days')}` }))]} />}</Field></>}
        {ingest && <div className="pair even"><NumField label={t('linesPerMinute')} tip={t('quotaTip')} tour="key-per-minute" value={v.perMinute} onChange={(perMinute) => set({ perMinute })} /><NumField label={t('perDay')} tip={t('quotaTip')} tour="key-daily" unit={sizes()[2]} value={v.dailyMb} onChange={(dailyMb) => set({ dailyMb })} /></div>}</div>
    </Drawer>
  )
}
