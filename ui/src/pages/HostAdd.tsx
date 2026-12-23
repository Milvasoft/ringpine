import { useEffect, useRef, useState } from 'react'
import { hostCommands, type HostWay } from '../hostCommands'
import { t, tf } from '../i18n'
import { api, qs, useApi, useProjects, type ApiError } from '../lib'
import { useCan } from '../me'
import { Code, Drawer, Err, Field, Icon, Link, Segments, Select, Switch } from '../ui'
import type { Host } from './Hosts'
import { ProjectField } from './Places'

const WAYS: HostWay[] = ['docker', 'compose', 'linux', 'windows', 'collector']

/** Yeni makine: anahtar, kurulum komutu ve ilk verinin gelmesini bekleyen satır. */
export function AddHost({ known, reload, onClose }: { known?: Host[]; reload: () => void; onClose: () => void }) {
  const can = useCan(), own = can('keys.manage'), { all } = useProjects(), here = new URLSearchParams(location.search).get('project') ?? ''
  const [mode, setMode] = useState(own ? 'new' : 'have'), [name, setName] = useState('servers'), [project, setProject] = useState(all.some((p) => p.id === (here || 'default')) ? here || 'default' : all[0]?.id ?? 'default')
  const [secret, setSecret] = useState(''), [typed, setTyped] = useState(''), [way, setWay] = useState<HostWay>('docker'), [logs, setLogs] = useState(true), [journal, setJournal] = useState(true), [docker, setDocker] = useState(false), [busy, setBusy] = useState(false), [err, setErr] = useState<ApiError>()
  const key = mode === 'new' ? secret : typed.trim(), ready = mode === 'have' || !!secret, service = way === 'linux' || way === 'windows'
  const create = async () => { setBusy(true); setErr(undefined); try { setSecret((await api<{ secret: string }>('/keys', { method: 'POST', body: { name: name.trim(), scope: 'ingest', days: null, project, service: '', perMinute: 0, dailyMb: 0 } })).secret) } catch (e) { setErr(e as ApiError) } finally { setBusy(false) } }
  // Pencere açıldığında listede olmayan ilk makine yeni gelendir
  const before = useRef<Set<string> | null>(null), now = useApi<Host[]>('/hosts', 5000), id = (h: Host) => h.project + '|' + h.name
  if (!before.current && (known ?? now.data)) before.current = new Set((known ?? now.data)!.filter((h) => h.up).map(id))
  const found = (now.data ?? []).filter((h) => h.up && before.current && !before.current.has(id(h)))
  useEffect(() => { if (found.length) reload() }, [found.length]) // eslint-disable-line
  return <Drawer title={t('hostAdd')} onClose={onClose}><div className="stack" data-tour-scope="host-form" style={{ gap: 18 }}>
    <p className="soft">{t('hostAddText')}</p>{err && <Err e={err} />}
    {own && <Segments label={t('hostKey')} tour="host-key-mode" value={mode} onChange={setMode} items={[{ id: 'new', label: t('hostKeyNew') }, { id: 'have', label: t('hostKeyHave') }]} />}
    {mode === 'new' ? (secret ? <p className="note row"><Icon n="check" /><span className="grow">{t('hostKeyMade')}</span></p> : <>
      <Field label={t('keyName')} tip={t('hostKeyTip')}>{(i) => <input id={i} className="input" data-autofocus data-tour="host-key-name" autoComplete="off" maxLength={80} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
      <ProjectField tour="host-project" tip={t('keyProjectTip')} all={false} value={project} onChange={setProject} />
      <div><button className="btn primary" data-tour="host-key-create" disabled={busy || !name.trim()} onClick={create}><Icon n="key" />{t('hostKeyCreate')}</button></div></>)
      : <Field label={t('hostKey')} tip={t('hostKeyPasteTip')}>{(i) => <input id={i} className="input mono" data-tour="host-key" autoComplete="off" spellCheck={false} placeholder="YOUR_KEY" value={typed} onChange={(e) => setTyped(e.target.value)} />}</Field>}
    {ready && <>
      <Field label={t('hostWay')}>{(i) => <Select id={i} label={t('hostWay')} tour="host-way" width="100%" value={way} onChange={(v) => setWay(v as HostWay)} options={WAYS.map((w) => ({ value: w, label: t(`hostWay.${w}`) }))} />}</Field>
      {service && <Switch label={t('hostDocker')} tip={t('hostDockerTip')} tour="host-with-docker" on={docker} onChange={setDocker} />}
      {way === 'linux' && <Switch label={t('hostLogsLinux')} tip={t('hostLogsTip')} tour="host-with-journal" on={journal} onChange={setJournal} />}
      {(service ? docker : way !== 'collector') && <Switch label={t('hostLogs')} tip={t('hostLogsTip')} tour="host-with-logs" on={logs} onChange={setLogs} />}
      <div className="stack" style={{ gap: 8 }}><p className="soft">{t(`hostWayText.${way}`)}</p>{hostCommands(location.origin, key || 'YOUR_KEY', way, logs, journal, docker).map((c, i) => <Code key={way + i} text={c} tour={i ? undefined : 'host-copy'} />)}
        {way !== 'collector' && <><p className="soft">{t('hostKeyAsk')}</p>{key && <Code key="key" text={key} tour="host-key-copy" />}</>}</div>
      {/^(localhost|127\.|\[::1\])/.test(location.hostname) && <p className="note warn">{t('hostLocalhost')}</p>}
      <div className={'note row wrap' + (found.length ? '' : ' hostwait')} role="status">{found.length ? <><Icon n="check" /><span className="grow">{tf('hostArrived', { name: found.map((h) => h.name).join(', ') })}</span><Link className="btn small primary" to={`/hosts/${encodeURIComponent(found[0].name)}` + qs({ in: all.length > 1 ? found[0].project : '' })}>{t('hostOpen')}</Link></> : <><i className="aidot" aria-hidden="true" /><span className="grow">{t('hostWaiting')}</span></>}</div></>}
  </div></Drawer>
}
