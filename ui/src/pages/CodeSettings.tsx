import { useState } from 'react'
import { ago, date, num, t, tErr, tf, tOr, when, type Key } from '../i18n'
import { api, qs, setParams, useApi, useLocation, useProjects } from '../lib'
import { send, useAct, useCan } from '../me'
import { AccountForm, Accounts, MatchCard, PipelineCard, type Account, type Matches } from './CodeAccounts'
import { Bar, Code, Confirm, Drawer, Empty, Err, Field, Head, Icon, InfoTip, Link, ProjectTag, Select, Switch, Tabs, useToast } from '../ui'

const TABS = ['repos', 'maps', 'hooks'] as const
const size = (n: number) => (n >= 1 << 30 ? `${num(Math.round((n / (1 << 30)) * 10) / 10)} GB` : n >= 1 << 20 ? `${num(Math.round((n / (1 << 20)) * 10) / 10)} MB` : `${num(Math.ceil(n / 1024))} KB`)

/** Kod ve sürümler: depo adresleri, yüklenen source map'ler, deploy haberleri. */
export function CodeSettings() {
  const { params } = useLocation(), can = useCan(), tabs = TABS.filter((x) => x !== 'maps' || can('deploys.write')), tab = tabs.find((x) => x === params.get('tab')) ?? 'repos', [add, setAdd] = useState(false), [connect, setConnect] = useState(false)
  return <>
    <Head title={t('srcPage')} tip={t('srcPageTip')}>{tab === 'repos' && <><button className="btn" data-tour="repo-new" aria-haspopup="dialog" onClick={() => setAdd(true)}>{t('srcNewRepo')}</button><button className="btn primary" data-tour="account-new" aria-haspopup="dialog" onClick={() => setConnect(true)}><Icon n="plus" />{t('accNew')}</button></>}{tab === 'hooks' && <button className="btn primary" data-tour="hook-new" aria-haspopup="dialog" onClick={() => setAdd(true)}><Icon n="plus" />{t('srcNewHook')}</button>}</Head>
    <Tabs value={tab} onChange={(id) => { setAdd(false); setConnect(false); setParams({ tab: id === 'repos' ? null : id }) }} items={[{ id: 'repos', label: t('srcRepos'), tour: 'code-tab-repos' }, { id: 'maps', label: t('srcMaps'), tour: 'code-tab-maps' }, { id: 'hooks', label: t('srcHooks'), tour: 'code-tab-hooks' }].filter((x) => (tabs as readonly string[]).includes(x.id))} />
    {tab === 'repos' ? <Repos add={add} onAdded={() => setAdd(false)} connect={connect} onConnected={() => setConnect(false)} /> : tab === 'maps' ? <Maps /> : <Hooks add={add} onAdded={() => setAdd(false)} />}
  </>
}
function ProjectField({ value, onChange, disabled }: { value: string; onChange: (v: string) => void; disabled?: boolean }) {
  const { all, many } = useProjects()
  return many ? <Field label={t('project')}>{(id) => disabled ? <input id={id} className="input" disabled value={all.find((p) => p.id === value)?.name ?? value} /> : <Select id={id} label={t('project')} tour="code-project" width="100%" value={value} onChange={onChange} options={all.map((p) => ({ value: p.id, label: p.name }))} />}</Field> : null
}

interface Rule { from: string; to: string }
interface Repo { project: string; service: string; kind: string; url: string; branch: string; template: string; paths: Rule[]; hasToken: boolean; ai: boolean; account?: string; /** Yalnızca yazılınca gider */ token?: string }
const REPO = { github: 'GitHub', gitlab: 'GitLab', bitbucket: 'Bitbucket', azure: 'Azure DevOps' } as const
const SAMPLE: Record<string, string> = { github: 'https://github.com/company/shop', gitlab: 'https://gitlab.com/company/shop', bitbucket: 'https://bitbucket.org/company/shop', azure: 'https://dev.azure.com/company/shop/_git/shop' }
function Repos({ add, onAdded, connect, onConnected }: { add: boolean; onAdded: () => void; connect: boolean; onConnected: () => void }) {
  const r = useApi<Repo[]>('/settings/repos'), accounts = useApi<Account[]>('/settings/accounts'), [version, setVersion] = useState(0), changed = () => { accounts.reload(); r.reload(); setVersion((v) => v + 1) }, [edit, setEdit] = useState<Repo | null>(null)
  return <>
    {(r.error ?? accounts.error) && <Err e={(r.error ?? accounts.error)!} retry={changed} />}
    <Accounts list={accounts.data ?? []} onChange={changed} />
    {!!accounts.data?.length && <MatchCard version={version} onLinked={() => { accounts.reload(); r.reload() }} />}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('service')}</th><th>{t('srcRepo')}</th><th>{t('srcBranch')}</th><th>{t('srcAiCol')}</th><th className="num">{t('srcPaths')}</th></tr></thead><tbody>{r.data.map((x) => <tr key={x.project + '|' + x.service} className="open" onClick={() => setEdit(x)}><td><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(x) }}>{x.service || t('allServices')}</button> <ProjectTag id={x.project} /></td><td className="any"><span className="tag">{REPO[x.kind as keyof typeof REPO] ?? t('srcCustom')}</span> <span className="soft">{x.url || x.template}</span></td><td className="mono soft">{x.branch || '–'}</td><td className="soft">{x.ai ? t('srcAiReads') : '–'}</td><td className="num">{num(x.paths.length)}</td></tr>)}</tbody></table></div> : <Empty title={t('srcNoRepos')} text={t('srcNoReposText')} />)}</div>
    {(add || edit) && <RepoForm x={edit} account={accounts.data?.find((a) => a.id === edit?.account)} onSaved={changed} onClose={() => { setEdit(null); onAdded() }} />}
    {connect && <AccountForm onSaved={changed} onClose={onConnected} />}
  </>
}
function RepoForm({ x, account, onSaved, onClose }: { x: Repo | null; /** Hesaptan bağlandıysa adres ve anahtar oradan gelir */ account?: Account; onSaved: () => void; onClose: () => void }) {
  const first: Repo = x ?? { project: 'default', service: '', kind: 'github', url: '', branch: '', template: '', paths: [], hasToken: false, ai: false }
  const [v, setV] = useState(first), [done, setDone] = useState(false), [del, setDel] = useState(false), act = useAct(), toast = useToast(), services = useApi<{ service: string }[]>('/services?from=7d'), [tried, setTried] = useState<{ ok: boolean; name?: string; branch?: string; files?: number; error?: string } | null>(null), trial = useAct(), known = useApi<Matches>(account ? '/settings/repos/matches' : null).data?.repos ?? []
  const dirty = !done && JSON.stringify(v) !== JSON.stringify(first), own = v.kind === 'custom', set = (c: Partial<Repo>) => { setTried(null); setV({ ...v, ...c }) }, path = (i: number, c: Partial<Rule>) => set({ paths: v.paths.map((p, k) => (k === i ? { ...p, ...c } : p)) })
  const save = async (close: () => void) => { if (await act.run(() => send('PUT', '/settings/repos', v))) { setDone(true); toast(t('saved')); onSaved(); close() } }
  const test = () => { setTried(null); return trial.run(async () => setTried(await api('/settings/repos/test', { method: 'POST', body: v }))) }
  let shut = () => {}
  return <Drawer title={x ? x.service || t('allServices') : t('srcNewRepo')} dirty={dirty} onClose={onClose} actions={x && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
    footer={(close) => { shut = close; return <><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="repo-save" disabled={act.busy || !(own ? v.template.trim() : v.url.trim()) || (!!x && !dirty)} onClick={() => save(close)}>{t('save')}</button></> }}>
    <div className="stack" data-tour-scope="repo-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
      <ProjectField value={v.project} onChange={(project) => set({ project })} disabled={!!x} />
      <Field label={t('service')} tip={t('srcRepoServiceTip')}>{(id) => x ? <input id={id} className="input" disabled value={v.service || t('allServices')} /> : <Select id={id} free label={t('service')} tour="repo-service" width="100%" value={v.service} onChange={(service) => set({ service })} options={[{ value: '', label: t('allServices') }, ...[...new Set((services.data ?? []).map((s) => s.service))].sort().map((s) => ({ value: s, label: s }))]} />}</Field>
      {account ? <Field label={t('accFrom')} tip={t('accFromText')}>{(id) => <input id={id} className="input" disabled value={account.name} />}</Field> : <Field label={t('srcHost')}>{(id) => <Select id={id} label={t('srcHost')} tour="repo-kind" width="100%" value={v.kind} onChange={(kind) => set({ kind })} options={[...Object.entries(REPO).map(([value, label]) => ({ value, label })), { value: 'custom', label: t('srcCustom') }]} />}</Field>}
      {own ? <Field label={t('srcTemplate')} tip={t('srcTemplateTip')}>{(id) => <input id={id} className="input mono" data-tour="repo-template" spellCheck={false} autoComplete="off" placeholder="https://git.example.com/shop/blob/{commit}/{path}#L{line}" value={v.template} onChange={(e) => set({ template: e.target.value })} />}</Field>
        : account ? <Field label={t('accRepo')}>{(id) => <Select id={id} label={t('accRepo')} tour="repo-pick" width="100%" value={v.url} onChange={(url) => { const h = known.find((k) => k.url === url); if (h) set({ url, branch: h.branch }) }} options={known.length ? known.map((k) => ({ value: k.url, label: k.name, note: k.group })) : [{ value: v.url, label: v.url }]} />}</Field>
        : <Field label={t('srcRepo')}>{(id) => <input id={id} className="input" type="url" data-tour="repo-url" spellCheck={false} autoComplete="off" placeholder={SAMPLE[v.kind]} value={v.url} onChange={(e) => set({ url: e.target.value })} />}</Field>}
      <Field label={t('srcBranch')} tip={t('srcBranchTip')}>{(id) => <input id={id} className="input mono" data-tour="repo-branch" spellCheck={false} autoComplete="off" placeholder="main" value={v.branch} onChange={(e) => set({ branch: e.target.value })} />}</Field>
      {!own && <>
        {!account && <><Field label={t('srcToken')} tip={t('srcTokenTip')}>{(id) => <div className="row"><input id={id} className="input mono grow" type="password" data-tour="repo-token" spellCheck={false} autoComplete="new-password" placeholder={v.hasToken && v.token === undefined ? t('srcTokenKept') : ''} value={v.token ?? ''} onChange={(e) => set({ token: e.target.value || undefined })} />{v.hasToken && v.token === undefined && <button className="btn" data-tour-act="never" onClick={() => set({ token: '', hasToken: false })}>{t('remove')}</button>}</div>}</Field>
        <p className="faint small">{t(`srcTokenNeeds.${v.kind}` as Key)}</p></>}
        <Switch label={t('srcAi')} tip={t('srcAiTip')} tour="repo-ai" on={v.ai} onChange={(ai) => set({ ai })} />
        <div className="stack" style={{ gap: 8 }}><button className="btn" style={{ justifySelf: 'start' }} data-tour="repo-test" disabled={trial.busy || !v.url.trim()} onClick={test}>{t(trial.busy ? 'srcTrying' : 'srcTry')}</button>
          <div role="status">{tried && (tried.ok ? <p className="note">{tf('srcTryOk', { name: tried.name!, branch: tried.branch!, n: num(tried.files!) })}</p> : <p className="note bad">{tErr({ message: tried.error! })}</p>)}</div>{trial.err && <Err e={trial.err} />}</div>
      </>}
      <div className="stack" style={{ gap: 8 }}><span className="row" style={{ gap: 6 }}><InfoTip text={t('srcPathsTip')} /><b style={{ fontWeight: 550 }}>{t('srcPaths')}</b></span>
        {v.paths.map((p, i) => <div className="row" key={i}><input className="input mono grow" aria-label={`${t('srcPathFrom')} ${i + 1}`} placeholder="/app/" spellCheck={false} value={p.from} onChange={(e) => path(i, { from: e.target.value })} /><Icon n="right" s={14} /><input className="input mono grow" aria-label={`${t('srcPathTo')} ${i + 1}`} placeholder="src/Shop/" spellCheck={false} value={p.to} onChange={(e) => path(i, { to: e.target.value })} /><button className="btn ghost icon" aria-label={`${t('remove')}: ${p.from || i + 1}`} onClick={() => set({ paths: v.paths.filter((_, k) => k !== i) })}><Icon n="close" s={14} /></button></div>)}
        {v.paths.length < 20 && <button className="btn small" style={{ justifySelf: 'start' }} data-tour="repo-path-add" onClick={() => set({ paths: [...v.paths, { from: '', to: '' }] })}><Icon n="plus" s={14} />{t('srcPathAdd')}</button>}</div>
    </div>
    {del && <Confirm text={tf('srcDeleteRepo', { name: x!.service || t('allServices') })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', '/settings/repos' + qs({ inProject: x!.project, service: x!.service })))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
  </Drawer>
}

interface Release { project: string; service: string; version: string; files: number | string; bytes: number | string; stored: number | string; created: string; used: string | null }
function Maps() {
  const r = useApi<{ days: number; max: number; releases: Release[] }>('/sourcemaps'), act = useAct(), [del, setDel] = useState<Release | null>(null), d = r.data
  const command = `RINGPINE_URL=${location.origin} RINGPINE_KEY=YOUR_KEY \\\n  node upload-sourcemaps.mjs dist --service web --version 1.4.2 --delete`
  return <>
    {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{d && (d.releases.length ? <div className="scroll"><table><thead><tr><th>{t('service')}</th><th>{t('version')}</th><th className="num">{t('srcFiles')}</th><th className="num">{t('srcStored')}</th><th>{t('srcUploaded')}</th><th>{t('srcUsed')}</th><th><span className="vh">{t('remove')}</span></th></tr></thead><tbody>{d.releases.map((x) => <tr key={x.project + '|' + x.service + '|' + x.version}><td>{x.service} <ProjectTag id={x.project} /></td><td className="mono">{x.version}</td><td className="num">{num(Number(x.files))}</td><td className="num">{size(Number(x.stored))}</td><td className="soft nowrap" title={when(x.created)}>{ago(x.created)}</td><td className="soft nowrap">{x.used ? ago(x.used) : t('never')}</td><td className="num"><button className="btn ghost icon" data-tour-act="never" aria-label={`${t('remove')}: ${x.service} ${x.version}`} title={t('remove')} onClick={() => setDel(x)}><Icon n="trash" /></button></td></tr>)}</tbody></table></div> : <Empty title={t('srcNoMaps')} text={t('srcNoMapsText')} />)}</div>
    <Symbols />
    <div className="card"><header><h2>{t('srcUploadTitle')}</h2></header><div className="body stack"><p className="soft">{t('srcUploadText')}</p><Code text={command} tour="sourcemaps-copy-command" />{d && <p className="faint">{tf('srcKept', { n: d.days, max: size(d.max) })}</p>}</div></div>
    {del && <Confirm text={tf('srcDeleteMaps', { name: `${del.service} ${del.version}` })} yes={t('remove')} onYes={() => act.run(async () => { await send('DELETE', '/sourcemaps' + qs({ project: del.project, service: del.service, version: del.version })); r.reload() })} onClose={() => setDel(null)} />}
  </>
}

interface SymbolFile { project: string; id: string; name: string; kind: string; arch: string; size: number; created: string }
const SYMBOL: Record<string, string> = { macho: 'dSYM', elf: 'ELF', proguard: 'R8 / ProGuard' }
/** iOS, Android ve yerel kodun sembolleri. sentry-cli yükler; burada görünür ve silinir. */
function Symbols() {
  const r = useApi<{ days: number; files: SymbolFile[] }>('/symbols'), act = useAct(), [del, setDel] = useState<SymbolFile | null>(null), d = r.data
  return <>
    {(r.error ?? act.err) && <Err e={(r.error ?? act.err)!} retry={r.reload} />}
    <div className="card"><header><h2 className="row" style={{ gap: 6 }}><InfoTip text={tf('symTip', { n: d?.days ?? 365 })} />{t('symTitle')}</h2></header><Bar on={r.loading} />{d && (d.files.length ? <div className="scroll"><table><thead><tr><th>{t('name')}</th><th>{t('kind')}</th><th>{t('symId')}</th><th className="num">{t('size')}</th><th>{t('srcUploaded')}</th><th><span className="vh">{t('remove')}</span></th></tr></thead><tbody>{d.files.map((x) => <tr key={x.project + '|' + x.id}><td className="any">{x.name} <ProjectTag id={x.project} /></td><td><span className="tag">{SYMBOL[x.kind] ?? x.kind}</span> <span className="soft">{x.arch}</span></td><td className="mono soft any">{x.id}</td><td className="num">{size(x.size)}</td><td className="soft nowrap" title={when(x.created)}>{ago(x.created)}</td><td className="num"><button className="btn ghost icon" data-tour-act="never" aria-label={`${t('remove')}: ${x.name} ${x.id}`} title={t('remove')} onClick={() => setDel(x)}><Icon n="trash" /></button></td></tr>)}</tbody></table></div> : <Empty title={t('symNone')} text={t('symNoneText')}><Link className="btn" to="/connect?group=sentry">{t('srcHowUpload')}</Link></Empty>)}</div>
    {del && <Confirm text={tf('symDelete', { name: del.name })} yes={t('remove')} onYes={() => act.run(async () => { await send('DELETE', `/symbols/${encodeURIComponent(del.id)}` + qs({ project: del.project })); r.reload() })} onClose={() => setDel(null)} />}
  </>
}

interface Hook { id: string; name: string; kind: 'github' | 'gitlab' | 'azure'; project: string; services: string[]; pipelines?: Record<string, string[]> | null; env: string; branch: string; workflow: string; dropV: boolean; enabled: boolean; url: string; last: { time: string; note: string; version: string; commits: number; pipeline?: string } | null }
const result = (l: NonNullable<Hook['last']>) => (l.note === 'deploy' ? tf('srcHookDeploy', { v: l.version }) : l.note === 'commits' ? tf('srcHookCommits', { n: l.commits }) : l.note === 'pipeline not listed' ? tf('srcHookNotListed', { name: l.pipeline || '?' }) : tOr(`srcHook.${l.note.replaceAll(' ', '_')}`, l.note))
function Hooks({ add, onAdded }: { add: boolean; onAdded: () => void }) {
  const r = useApi<Hook[]>('/settings/hooks'), accounts = useApi<Account[]>('/settings/accounts'), [edit, setEdit] = useState<Hook | null>(null)
  return <>
    {!!accounts.data?.some((a) => a.linked > 0) && <PipelineCard />}
    {r.error && <Err e={r.error} retry={r.reload} />}
    <div className="card"><Bar on={r.loading} />{r.data && (r.data.length ? <div className="scroll"><table><thead><tr><th>{t('name')}</th><th>{t('service')}</th><th>{t('env')}</th><th>{t('srcHookLast')}</th></tr></thead><tbody>{r.data.map((h) => <tr key={h.id} className="open" onClick={() => setEdit(h)}><td className="nowrap"><button className="link plain" onClick={(e) => { e.stopPropagation(); setEdit(h) }}>{h.name}</button> <span className="tag">{REPO[h.kind]}</span>{!h.enabled && <span className="tag" style={{ marginLeft: 6 }}>{t('switchedOff')}</span>}</td><td className="any">{h.services.join(', ')} <ProjectTag id={h.project} /></td><td className="soft">{h.env || t('srcEnvFromEvent')}</td><td className="soft any">{h.last ? <span title={date(h.last.time)}>{ago(h.last.time)}: {result(h.last)}</span> : t('never')}</td></tr>)}</tbody></table></div> : <Empty title={t('srcNoHooks')} text={t('srcNoHooksText')} />)}</div>
    {(add || edit) && <HookForm h={edit} onSaved={r.reload} onClose={() => { setEdit(null); onAdded() }} />}
  </>
}
function HookForm({ h, onSaved, onClose }: { h: Hook | null; onSaved: () => void; onClose: () => void }) {
  const first = { name: h?.name ?? '', kind: h?.kind ?? ('github' as Hook['kind']), project: h?.project ?? 'default', services: h?.services.join(', ') ?? '', pipelines: Object.entries(h?.pipelines ?? {}).map(([k, x]) => `${k} = ${x.join(', ')}`).join('\n'), env: h?.env ?? '', branch: h?.branch ?? '', workflow: h?.workflow ?? '', dropV: h?.dropV ?? true, enabled: h?.enabled ?? true }
  const [v, setV] = useState(first), [done, setDone] = useState(false), [del, setDel] = useState(false), [fresh, setFresh] = useState<{ url: string; secret: string }>(), act = useAct(), toast = useToast(), [typing, setTyping] = useState(false)
  const dirty = !done && JSON.stringify(v) !== JSON.stringify(first), set = (c: Partial<typeof v>) => setV({ ...v, ...c }), names = (x: string) => x.split(',').map((y) => y.trim()).filter(Boolean), services = names(v.services), hub = v.kind === 'github', azure = v.kind === 'azure'
  // Satır başına bir pipeline: "ad = servis, servis". Adın içinde "=" olabilir, son eşittir ayırır
  const lines = v.pipelines.split('\n').map((x) => x.trim()).filter(Boolean).map((x) => { const i = x.lastIndexOf('='); return { text: x, name: x.slice(0, Math.max(i, 0)).trim(), to: i < 0 ? [] : names(x.slice(i + 1)) } }), wrong = lines.find((x, i) => !x.name || !x.to.length || lines.findIndex((y) => y.name.toLowerCase() === x.name.toLowerCase()) !== i)
  const ready = azure ? lines.length > 0 && !wrong : services.length > 0
  const save = (close: () => void, newSecret = false) => act.run(async () => {
    const b = { ...(newSecret ? { ...first, services: h!.services, pipelines: h!.pipelines } : { ...v, services, pipelines: azure ? Object.fromEntries(lines.map((x) => [x.name, x.to])) : null }), newSecret }, x = await (h ? send<{ url: string; secret: string | null }>('PUT', `/settings/hooks/${h.id}`, b) : send<{ url: string; secret: string | null }>('POST', '/settings/hooks', b))
    onSaved()
    if (x.secret) { setDone(true); setFresh({ url: x.url, secret: x.secret }) } else { setDone(true); toast(t('saved')); close() }
  })
  const text = (f: 'name' | 'services' | 'env' | 'branch' | 'workflow', label: string, hint: string, tip?: string) => <Field label={label} tip={tip}>{(id) => <input id={id} className="input" data-tour={`hook-${f}`} autoComplete="off" spellCheck={false} placeholder={hint} value={v[f]} onChange={(e) => set({ [f]: e.target.value })} />}</Field>
  let shut = () => {}
  if (fresh) return <Drawer title={t('srcHookReady')} onClose={onClose} footer={(close) => <button className="btn primary" onClick={close}>{t('close')}</button>}>
    <div className="stack" style={{ gap: 16 }}><p className="note warn" role="status">{t('srcSecretOnce')}</p><b style={{ fontWeight: 550 }}>{t('srcHookUrl')}</b><Code text={fresh.url} tour="hook-copy-url" /><b style={{ fontWeight: 550 }}>{t(hub ? 'srcSecret' : azure ? 'password' : 'srcSecretToken')}</b><Code text={fresh.secret} tour="hook-copy-secret" /><p className="soft">{t(hub ? 'srcHookHelpGithub' : azure ? 'srcHookHelpAzure' : 'srcHookHelpGitlab')}</p></div>
  </Drawer>
  return <Drawer title={h ? h.name : t('srcNewHook')} dirty={dirty} onClose={onClose} actions={h && <button className="btn ghost icon" data-tour-act="never" aria-label={t('remove')} onClick={() => setDel(true)}><Icon n="trash" /></button>}
    footer={(close) => { shut = close; return <>{h && <button className="btn" data-tour="hook-new-secret" data-tour-act="never" disabled={act.busy || dirty} onClick={() => save(close, true)}>{t('srcNewSecret')}</button>}<span className="grow" /><button className="btn" onClick={close}>{t('cancel')}</button><button className="btn primary" data-tour="hook-save" disabled={act.busy || !v.name.trim() || !ready || (!!h && !dirty)} onClick={() => save(close)}>{t('save')}</button></> }}>
    <div className="stack" data-tour-scope="hook-form" style={{ gap: 16 }}>{act.err && <Err e={act.err} />}
      {!h && <Field label={t('srcHost')}>{(id) => <Select id={id} label={t('srcHost')} tour="hook-kind" width="100%" value={v.kind} onChange={(kind) => set({ kind: kind as Hook['kind'] })} options={[{ value: 'github', label: 'GitHub' }, { value: 'gitlab', label: 'GitLab' }, { value: 'azure', label: 'Azure DevOps' }]} />}</Field>}
      {text('name', t('name'), 'company/shop')}
      <ProjectField value={v.project} onChange={(project) => set({ project })} />
      {azure ? <div className="stack" style={{ gap: 6 }}><Field label={t('srcPipelines')} tip={t('srcPipelinesTip')}>{(id) => <textarea id={id} className="input mono" rows={6} data-tour="hook-pipelines" autoComplete="off" spellCheck={false} maxLength={40000} placeholder={'Deploy API = api, worker\nDeploy web = web'} onFocus={() => setTyping(true)} onBlur={() => setTyping(false)} aria-invalid={!!wrong && !typing} value={v.pipelines} onChange={(e) => set({ pipelines: e.target.value })} />}</Field>{wrong && !typing && <p className="note warn" role="status">{tf('srcPipelineWrong', { line: wrong.text })}</p>}</div> : text('services', t('srcHookServices'), 'api, web', t('srcHookServicesTip'))}
      {text('env', t('env'), 'production', t(azure ? 'srcHookEnvAzureTip' : 'srcHookEnvTip'))}
      {!azure && text('workflow', t(hub ? 'srcWorkflow' : 'srcPipeline'), 'Deploy', t(hub ? 'srcWorkflowTip' : 'srcPipelineTip'))}
      {(azure || v.workflow.trim()) && text('branch', t('srcBranch'), 'main', t(azure ? 'srcHookBranchAzureTip' : 'srcHookBranchTip'))}
      {!azure && <Switch label={t('srcDropV')} tip={t('srcDropVTip')} tour="hook-drop-v" on={v.dropV} onChange={(dropV) => set({ dropV })} />}
      <Switch label={t('enabled')} tour="hook-enabled" on={v.enabled} onChange={(enabled) => set({ enabled })} />
      {h && <div className="stack" style={{ gap: 6 }}><b style={{ fontWeight: 550 }}>{t('srcHookUrl')}</b><Code text={h.url} tour="hook-copy-url" /></div>}</div>
    {del && <Confirm text={tf('srcDeleteHook', { name: h!.name })} yes={t('remove')} onYes={async () => { if (await act.run(() => send('DELETE', `/settings/hooks/${h!.id}`))) { setDone(true); onSaved(); shut() } }} onClose={() => setDel(false)} />}
  </Drawer>
}
