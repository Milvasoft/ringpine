import { useEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { Answer, place, stream, useAi, whereTo } from '../ai'
import { t, tErr, tf, tOr, useLang, when, type Key } from '../i18n'
import { api, ApiError, copy, qs, useApi } from '../lib'
import { useCan } from '../me'
import { Bar, Drawer, Empty, Err, Icon, InfoTip, Link, useToast } from '../ui'

/** Teşhis edilecek şey: bir hata, bir log satırı, bir istek ya da bir zaman aralığı. */
export interface Subject { pattern?: string; log?: string; trace?: string; from?: string | null; to?: string | null; service?: string | null; env?: string | null; project?: string }
interface Look { id: string; state: 'found' | 'none' | 'missing' | 'failed'; note: string }
interface Step { tool: string; args: Record<string, string>; ok?: boolean }
interface Finding { time: string; source: string; text: string; ref: string; url: string }
interface CodeFix { path: string; why: string; state: 'ready' | 'old' | 'unchecked'; patch: string; old: string; new: string; at: string; url: string }
interface Result { summary: string; cause: string; confidence: 'high' | 'medium' | 'low'; evidence: Finding[]; ruledOut: string[]; now: string[]; later: string[]; fixes: CodeFix[]; missing: string[]; text: string }
interface Diagnosis { id: string; at: string; by: string; mine: boolean; service: string; title: string; model: string; looked: Look[]; steps: Step[]; result: Result }
interface Earlier { id: string; at: string; by: string }
const ALL = ['logs', 'trace', 'calls', 'servers', 'monitors', 'alerts', 'deploys', 'metrics', 'code']

/** Sağda açılan teşhis. AI kurulu değilse yalnızca kurabilecek kişiye görünür. */
export function DiagnoseButton({ subject, tour, primary = true, small, disabled }: { subject: Subject; tour: string; primary?: boolean; small?: boolean; disabled?: boolean }) {
  const can = useCan(), ai = useAi(), [open, setOpen] = useState(false)
  if (!ai.data || (!ai.data.ready && !can('settings.manage'))) return null
  return <><button className={'btn' + (primary ? ' primary' : '') + (small ? ' small' : '')} data-tour={tour} aria-haspopup="dialog" disabled={disabled} onClick={() => setOpen(true)}><Icon n="spark" s={small ? 14 : undefined} />{t('dgButton')}</button>{open && createPortal(<Panel subject={subject} ready={ai.data.ready} host={ai.data.host} onClose={() => setOpen(false)} />, document.body)}</>
}

function Panel({ subject, ready, host, onClose }: { subject: Subject; ready: boolean; host: string; onClose: () => void }) {
  const lang = useLang(), stop = useRef<AbortController>(null), began = useRef(false)
  const [busy, setBusy] = useState(false), [stage, setStage] = useState('evidence'), [looked, setLooked] = useState<Look[]>(), [steps, setSteps] = useState<Step[]>([]), [d, setD] = useState<Diagnosis>(), [err, setErr] = useState<string>()
  // Bu hata için daha önce yapılmış teşhis varsa yeniden para harcanmaz, o gösterilir
  const old = useApi<Earlier[]>(ready && subject.pattern ? '/ai/diagnoses' + qs({ pattern: subject.pattern, limit: 1 }) : null)
  useEffect(() => () => stop.current?.abort(), [])
  const run = async () => {
    const c = (stop.current = new AbortController())
    setBusy(true); setStage('evidence'); setLooked(undefined); setSteps([]); setD(undefined); setErr(undefined)
    try {
      let end = false
      await stream('/ai/diagnose', { ...subject, language: lang, zone: Intl.DateTimeFormat().resolvedOptions().timeZone }, c.signal, (m) => {
        if (m.stage) setStage(m.stage)
        if (m.looked) setLooked(m.looked)
        if (m.step) setSteps((x) => { const s = [...x]; s[m.step.n] = m.step; return s })
        if (m.error) { end = true; setErr(m.error) }
        if (m.done) { end = true; setD(m.diagnosis) }
      })
      if (!end) setErr('ai_failed')
    } catch (e) { setErr((e as Error).name === 'AbortError' ? 'ai_stopped' : e instanceof ApiError ? e.message : 'offline') } finally { if (stop.current === c) setBusy(false) }
  }
  const waiting = !!subject.pattern && !old.data && !old.error
  useEffect(() => {
    if (!ready || waiting || began.current) return
    began.current = true
    const x = old.data?.[0]
    if (!x) { run(); return }
    api<Diagnosis>('/ai/diagnoses/' + x.id).then(setD, () => run())
  }, [ready, waiting])
  return (
    <Drawer wide title={t('dgTitle')} onClose={onClose}
      actions={ready && (busy ? <button className="btn" data-tour="diagnose-stop" onClick={() => stop.current?.abort()}><Icon n="stop" />{t('aiStop')}</button> : (d || err) && <button className="btn" data-tour="diagnose-again" onClick={run}><Icon n="spark" />{t('dgAgain')}</button>)}
      footer={ready ? () => <p className="faint small grow">{whereTo(host)} {t('dgNote')}</p> : undefined}>
      {!ready ? <Empty title={t('aiSetUpFirst')} text={t('aiSetUpText')}><Link className="btn primary" to="/settings/ai">{t('aiSetUp')}</Link></Empty> : <>
        <Bar on={waiting} />
        {busy && <div className="stack"><p className="row"><span className="aidot" aria-hidden="true" />{t(`dgStage.${stage}` as Key)}</p><Looked list={looked} /><Steps list={steps} /></div>}
        {err && (err === 'ai_stopped' ? <p className="faint">{t('dgStopped')}</p> : <Err e={new ApiError(0, err)} />)}
        {d && <Report d={d} onGo={onClose} />}
      </>}
      <span className="vh" role="status">{busy ? t(`dgStage.${stage}` as Key) : d ? t('dgReady') : ''}</span>
    </Drawer>
  )
}

/** Hangi verilere bakıldığı: eksik olan da görünür, neyin eklenmesi gerektiği anlaşılır. */
function Looked({ list }: { list?: Look[] }) {
  return <ul className="looked" aria-label={t('dgLooked')} aria-busy={!list}>{ALL.map((id) => {
    const x = list?.find((l) => l.id === id), state = x?.state ?? 'wait'
    return <li key={id} className={state}><Icon n={state === 'wait' ? 'clock' : state === 'failed' ? 'close' : state === 'missing' ? 'minus' : 'check'} s={14} /><b>{t(`dgPart.${id}` as Key)}</b><span>{state === 'wait' ? '' : x!.note ? tOr(`dgWhy.${x!.note}`, tErr({ message: x!.note })) : t(`dgState.${state}` as Key)}</span></li>
  })}</ul>
}
function Steps({ list }: { list: Step[] }) {
  const s = list.filter(Boolean)
  return s.length === 0 ? null : <div className="aisteps"><ol>{s.map((x, i) => { const a = Object.entries(x.args ?? {}).filter(([, v]) => v !== '').map(([k, v]) => `${k}: ${v}`).join(', '); return <li key={i}><span className={x.ok === false ? 'bad' : ''}><Icon n={x.ok === undefined ? 'clock' : x.ok ? 'check' : 'close'} s={14} /></span><span>{tOr(`aiTool.${x.tool}`, x.tool)}{x.ok === false && <span className="faint"> · {t('aiStepFailed')}</span>}</span><span className="mono faint cut" title={a}>{a}</span></li> })}</ol></div>
}

function Report({ d, onGo }: { d: Diagnosis; onGo: () => void }) {
  const r = d.result, toast = useToast(), [more, setMore] = useState(false)
  const patch = r.fixes.map((f) => f.patch).filter(Boolean).join('')
  return <div className="stack dg" style={{ gap: 24 }}>
    <section className="stack" style={{ gap: 10 }}>
      {d.title && <p className="mono faint cut" title={d.title}>{d.service && d.service + '  '}{d.title}</p>}
      {r.text ? <><p className="note">{t('dgPlain')}</p><Answer text={r.text} /></> : <><h3 className="dgsum">{r.summary}</h3><p className="row soft"><span className={'sure ' + r.confidence} aria-hidden="true"><i /><i /><i /></span>{t(`dgSure.${r.confidence}` as Key)}</p><Answer text={r.cause} /></>}
    </section>
    {r.now.length > 0 && <section><h3>{t('dgNow')}</h3><Answer text={r.now.map((x, i) => `${i + 1}. ${line(x)}`).join('\n')} /></section>}
    {r.fixes.length > 0 && <section className="stack"><div className="row"><h3 className="grow">{t('dgFix')}</h3><InfoTip text={t('dgPatchTip')} />{patch && <button className="btn small" data-tour="diagnose-copy-patch" onClick={() => copy(patch).then(() => toast(t('copied')))}><Icon n="copy" s={14} />{t('dgCopyPatch')}</button>}</div>{r.fixes.map((f, i) => <CodeChange key={i} f={f} />)}</section>}
    {r.evidence.length > 0 && <section><h3>{t('dgWhyThis')}</h3><ol className={'proof' + (r.evidence.some((x) => x.time) ? '' : ' plain')}>{r.evidence.map((x, i) => <li key={i}><span className="faint">{clock(x.time)}</span><div><b>{t(`dgSource.${x.source}` as Key)}</b> {x.text} <Where x={x} onGo={onGo} /></div></li>)}</ol></section>}
    {r.later.length > 0 && <section><h3>{t('dgLater')}</h3><Answer text={r.later.map((x) => `- ${line(x)}`).join('\n')} /></section>}
    {r.ruledOut.length > 0 && <section><h3>{t('dgRuledOut')}</h3><Answer text={r.ruledOut.map((x) => `- ${line(x)}`).join('\n')} /></section>}
    {r.missing.length > 0 && <section><h3>{t('dgMissing')}</h3><Answer text={r.missing.map((x) => `- ${line(x)}`).join('\n')} /></section>}
    <section className="stack" style={{ gap: 10 }}><button type="button" className="link plain row" style={{ justifySelf: 'start' }} data-tour="diagnose-looked" aria-expanded={more} onClick={() => setMore(!more)}><Icon n={more ? 'down' : 'right'} s={14} />{t('dgLooked')}</button>{more && <><Looked list={d.looked} /><Steps list={d.steps} /></>}
      <p className="faint small">{[d.model, when(d.at), d.by].filter(Boolean).join(' · ')}</p></section>
  </div>
}
/** Model UTC yazar; kişi kendi saatini görür. Okunamayan zaman olduğu gibi kalır. */
const clock = (s: string) => { const m = /^(\d{4}-\d\d-\d\d)[ T](\d\d:\d\d(?::\d\d(?:\.\d+)?)?)\s*(?:Z|UTC)?$/.exec(s.trim()); return m ? when(`${m[1]}T${m[2].slice(0, 8)}Z`) : s }
const line = (s: string) => s.replace(/\s*\n\s*/g, ' ')
const Where = ({ x, onGo }: { x: Finding; onGo: () => void }) => {
  const i = x.ref.indexOf(':'), kind = x.ref.slice(0, i), id = x.ref.slice(i + 1)
  if (i < 0) return null
  if (place[kind]) return <Link className="cite" to={place[kind](id)} onClick={onGo}>{t(`aiCite.${kind}` as Key)} {id.length > 10 ? '…' + id.slice(-6) : id}</Link>
  const label = kind === 'commit' ? id.slice(0, 10) : id.split('/').pop()
  return x.url ? <a className="cite" href={x.url} target="_blank" rel="noreferrer noopener" title={id}>{label}</a> : <span className="cite off" title={id}>{label}</span>
}

/** Önerilen değişiklik. Depoya hiçbir şey yazılmaz; kişi yamayı kopyalayıp kendisi uygular. */
function CodeChange({ f }: { f: CodeFix }) {
  const rows = f.patch ? f.patch.split('\n').filter((l, i, a) => !/^(diff --git|--- |\+\+\+ |index )/.test(l) && !(i === a.length - 1 && !l)) : [...f.old.split('\n').map((l) => '-' + l), ...f.new.split('\n').map((l) => '+' + l)]
  return <div className="stack" style={{ gap: 8 }}>
    <p>{f.why}</p>
    <div className="patch" translate="no"><div className="row"><span className="mono any grow">{f.url ? <a className="link" href={f.url} target="_blank" rel="noreferrer noopener">{f.path}</a> : f.path}</span></div>
      <div className="scroll" tabIndex={0} role="region" aria-label={f.path}><pre>{rows.map((l, i) => <span key={i} className={l[0] === '+' ? 'add' : l[0] === '-' ? 'del' : l.startsWith('@@') ? 'at' : ''}>{l || ' '}{'\n'}</span>)}</pre></div></div>
    <p className={'small ' + (f.state === 'ready' ? 'faint' : 'note warn')}>{f.state === 'ready' ? tf('dgFixReady', { at: f.at }) : t(f.state === 'old' ? 'dgFixOld' : 'dgFixUnchecked')}</p>
  </div>
}
