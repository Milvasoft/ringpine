import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { Answer, stream, useAi, whereTo } from '../ai'
import { num, t, tErr, tf, tOr, useLang, when } from '../i18n'
import { api, ApiError, setParams, useApi } from '../lib'
import { useCan } from '../me'
import { Bar, Confirm, Drawer, Empty, Err, Icon, Link, useDismiss } from '../ui'

export interface Place { page: string; from?: string | null; to?: string | null; service?: string | null; env?: string | null; query?: string | null }
interface Step { tool: string; args: Record<string, string>; ok?: boolean; ms?: number }
interface Message { role: 'user' | 'assistant'; text: string; steps?: Step[] | null; cites?: string[] | null; error?: string | null; model?: string | null; tokens?: number }
const zone = () => Intl.DateTimeFormat().resolvedOptions().timeZone

/** Sohbeti açan düğme. AI kurulu değilse yalnızca kurabilecek kişiye görünür. */
export function AskButton({ place, tour }: { place: Place; tour: string }) {
  const can = useCan(), ai = useAi(), [open, setOpen] = useState(false)
  if (!ai.data || (!ai.data.ready && !can('settings.manage'))) return null
  return <><button className="btn" data-tour={tour} onClick={() => setOpen(true)}><Icon n="spark" />{t('aiAsk')}</button>{open && <Ask place={place} ready={ai.data.ready} host={ai.data.host} onClose={() => setOpen(false)} />}</>
}

function Ask({ place, ready, host, onClose }: { place: Place; ready: boolean; host: string; onClose: () => void }) {
  const [id, setId] = useState(''), [all, setAll] = useState<Message[]>([]), [text, setText] = useState(''), [busy, setBusy] = useState(false), [err, setErr] = useState<ApiError>(), [list, setList] = useState(false)
  const lang = useLang(), stop = useRef<AbortController>(null), end = useRef<HTMLDivElement>(null), box = useRef<HTMLTextAreaElement>(null), field = useId()
  useEffect(() => () => stop.current?.abort(), [])
  // Yeni yazı geldikçe aşağı iner; kişi yukarı kaydırdıysa yerinde kalır
  useEffect(() => { const b = end.current?.closest('.body'); if (b && b.scrollHeight - b.scrollTop - b.clientHeight < 160) b.scrollTop = b.scrollHeight }, [all])
  const last = (f: (m: Message) => Message) => setAll((x) => [...x.slice(0, -1), f(x[x.length - 1])])
  // Bırakılan yanıt artık bu sohbetin değildir: geç gelen parçası ya da hatası yeni sohbete yazılmaz
  const leave = () => { stop.current?.abort(); stop.current = null; setBusy(false) }
  const reset = () => { leave(); setId(''); setAll([]); setErr(undefined); setList(false); box.current?.focus() }
  const send = async () => {
    const q = text.trim()
    if (!q || busy) return
    const c = (stop.current = new AbortController())
    setErr(undefined); setBusy(true); setText(''); setAll((x) => [...x, { role: 'user', text: q }, { role: 'assistant', text: '', steps: [] }])
    const mine = () => stop.current === c
    try {
      let done = false
      await stream('/ai/ask', { chat: id || null, text: q, place, language: lang, zone: zone() }, c.signal, (m) => {
        if (!mine()) return
        if (m.chat) setId(m.chat)
        if (m.reset) last((x) => ({ ...x, text: '' }))
        if (m.text) last((x) => ({ ...x, text: x.text + m.text }))
        if (m.step) last((x) => { const s = [...(x.steps ?? [])]; s[m.step.n] = m.step; return { ...x, steps: s } })
        if (m.done) { done = true; last((x) => ({ ...x, cites: m.cites, error: m.error, model: m.model, tokens: m.input + m.output })) }
      })
      if (!done && mine()) last((x) => ({ ...x, error: 'ai_failed' }))
    } catch (e) {
      if (!mine()) return
      if ((e as Error).name === 'AbortError') last((x) => ({ ...x, error: 'ai_stopped' }))
      // Başlamadan reddedilen soru kutuya geri döner
      else if (e instanceof ApiError) { setErr(e); setAll((x) => x.slice(0, -2)); setText(q) }
      else last((x) => ({ ...x, error: 'offline' }))
    } finally { if (mine()) setBusy(false) }
  }
  const load = async (x: string) => { leave(); setErr(undefined); try { const r = await api<{ messages: Message[] }>(`/ai/chats/${x}`); setAll(r.messages); setId(x); setList(false) } catch (e) { setErr(e as ApiError) } }
  return (
    <Drawer title={list ? t('aiChats') : t('aiAsk')} onClose={onClose}
      actions={ready && <>{(all.length > 0 || list) && <button className="btn ghost" data-tour="ai-chat-new" onClick={reset}><Icon n="plus" />{t('aiNew')}</button>}{!list && <button className="btn ghost icon" data-tour="ai-chat-list" aria-label={t('aiChats')} title={t('aiChats')} onClick={() => setList(true)}><Icon n="clock" /></button>}</>}
      footer={ready && !list ? () => <div className="stack grow" style={{ gap: 6 }}>
        <div className="askbox"><label className="vh" htmlFor={field}>{t('aiQuestion')}</label>
          <textarea id={field} ref={box} data-autofocus className="input" data-tour="ai-question" rows={2} maxLength={4000} placeholder={t('aiQuestionHint')} value={text} onChange={(e) => setText(e.target.value)} onKeyDown={(e) => { if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) { e.preventDefault(); send() } }} />
          {busy ? <button className="btn icon" data-tour="ai-stop" aria-label={t('aiStop')} title={t('aiStop')} onClick={() => stop.current?.abort()}><Icon n="stop" /></button> : <button className="btn primary icon" data-tour="ai-send" aria-label={t('aiSend')} title={t('aiSend')} disabled={!text.trim()} onClick={send}><Icon n="up" /></button>}</div>
        <p className="faint small">{whereTo(host)} {t('aiNote')}</p></div> : undefined}>
      {err && <Err e={err} />}
      {!ready ? <Empty title={t('aiSetUpFirst')} text={t('aiSetUpText')}><Link className="btn primary" to="/settings/ai">{t('aiSetUp')}</Link></Empty>
        : list ? <Chats now={id} onPick={load} onGone={(x) => { if (x === id) { leave(); setId(''); setAll([]) } }} />
        : all.length === 0 ? <div className="stack"><p className="soft">{t('aiAskText')}</p><div className="stack" style={{ gap: 4, justifyItems: 'start' }}>{[t('aiTry1'), t('aiTry2'), t('aiTry3')].map((x) => <button key={x} className="btn asktry" onClick={() => { setText(x); box.current?.focus() }}>{x}</button>)}</div></div>
        : <div className="talk">{all.map((m, i) => m.role === 'user' ? <div className="mine" key={i}>{m.text}</div> : <Said key={i} m={m} busy={busy && i === all.length - 1} onGo={onClose} />)}</div>}
      <span className="vh" role="status">{busy ? t('aiWorking') : all.length > 0 ? t('aiReady') : ''}</span>
      <div ref={end} />
    </Drawer>
  )
}

function Said({ m, busy, onGo }: { m: Message; busy: boolean; onGo: () => void }) {
  const [open, setOpen] = useState(false), steps = (m.steps ?? []).filter(Boolean), show = open || (busy && !m.text)
  return <div className="stack" aria-busy={busy}>
    {steps.length > 0 && <div className="aisteps"><button type="button" className="link plain row" aria-expanded={show} onClick={() => setOpen(!open)}><Icon n={show ? 'down' : 'right'} s={14} />{tf(steps.length === 1 ? 'aiStep1' : 'aiSteps', { n: num(steps.length) })}</button>
      {show && <ol>{steps.map((s, i) => <li key={i}><span className={s.ok === false ? 'bad' : ''}><Icon n={s.ok === undefined ? 'clock' : s.ok ? 'check' : 'close'} s={14} /></span><span>{tOr(`aiTool.${s.tool}`, s.tool)}{s.ok === false && <span className="faint"> · {t('aiStepFailed')}</span>}</span><span className="mono faint cut" title={args(s)}>{args(s)}</span></li>)}</ol>}</div>}
    {busy && !m.text && <p className="faint row"><span className="aidot" aria-hidden="true" />{t('aiWorking')}</p>}
    {m.text && <Answer text={m.text} cites={m.cites ?? undefined} onGo={onGo} />}
    {m.error && (m.error === 'ai_stopped' ? <p className="faint">{t('aiStopped')}</p> : <div className={'note ' + (m.error === 'ai_cut' ? 'warn' : 'bad')} role="alert">{tErr({ message: m.error })}</div>)}
    {!busy && m.model && <p className="faint small">{m.model}{!!m.tokens && ` · ${num(m.tokens)} ${t('tokens')}`}</p>}
  </div>
}
const args = (s: Step) => Object.entries(s.args ?? {}).filter(([, v]) => v !== '').map(([k, v]) => `${k}: ${v}`).join(', ')

function Chats({ now, onPick, onGone }: { now: string; onPick: (id: string) => void; onGone: (id: string) => void }) {
  const r = useApi<{ id: string; title: string; updated: string }[]>('/ai/chats'), [gone, setGone] = useState<string | null>(null), [err, setErr] = useState<ApiError>()
  const del = async (id: string) => { setErr(undefined); try { await api(`/ai/chats/${id}`, { method: 'DELETE' }); onGone(id); r.reload() } catch (e) { setErr(e as ApiError) } }
  return <>
    {(r.error ?? err) && <Err e={(r.error ?? err)!} retry={r.error ? r.reload : undefined} />}<Bar on={r.loading} />
    {r.data && (r.data.length === 0 ? <Empty title={t('aiNoChats')} text={t('aiChatsText')} /> : <><p className="faint small">{t('aiChatsText')}</p><ul className="chatlist">{r.data.map((c) => <li key={c.id}><button className={'opt' + (c.id === now ? ' on' : '')} onClick={() => onPick(c.id)}><span className="cut grow">{c.title}</span><time className="faint nowrap" dateTime={c.updated}>{when(c.updated)}</time></button><button className="btn ghost icon small" data-tour-act="never" aria-label={tf('aiDeleteChat', { title: c.title })} title={t('remove')} onClick={() => setGone(c.id)}><Icon n="trash" s={14} /></button></li>)}</ul></>)}
    {gone && <Confirm text={t('aiDeleteAsk')} yes={t('remove')} onYes={() => del(gone)} onClose={() => setGone(null)} />}
  </>
}

/** Cümleden arama yazar. Sonuç önce gösterilir, düğmeye basılmadan çalışmaz. */
export function Words({ onOpen }: { onOpen: () => void }) {
  const [open, setOpen] = useState(false), [text, setText] = useState(''), [busy, setBusy] = useState(false), [err, setErr] = useState<ApiError>(), [d, setD] = useState<{ query: string; from: string; to: string } | null>(null)
  const close = useCallback(() => setOpen(false), []), ref = useDismiss(open, close), field = useId(), stop = useRef<AbortController>(null)
  useEffect(() => () => stop.current?.abort(), [])
  const ask = async () => {
    if (!text.trim() || busy) return
    const c = (stop.current = new AbortController())
    setBusy(true); setErr(undefined); setD(null)
    try { setD(await api('/ai/query', { method: 'POST', body: { text: text.trim(), zone: zone() }, signal: c.signal })) } catch (e) { if ((e as Error).name !== 'AbortError') setErr(e as ApiError) } finally { setBusy(false) }
  }
  const use = () => { setParams({ q: d!.query, ...(d!.from ? { from: d!.from, to: d!.to || null } : {}), live: null }); setD(null); setText(''); close() }
  return <div className="words" ref={ref}>
    <button type="button" className="btn ghost icon" data-tour="logs-words" aria-expanded={open} aria-label={t('aiWords')} title={t('aiWords')} onClick={() => { setOpen(!open); onOpen() }}><Icon n="spark" /></button>
    {open && <div className="pop wordspop" role="group" aria-label={t('aiWords')}>
      <label htmlFor={field}>{t('aiWordsLabel')}</label>
      <div className="row"><input id={field} className="input" autoFocus data-tour="logs-words-text" autoComplete="off" maxLength={1000} placeholder={t('aiWordsHint')} value={text} onChange={(e) => { setText(e.target.value); setD(null) }} onKeyDown={(e) => { if (e.key === 'Enter' && !e.nativeEvent.isComposing) { e.preventDefault(); if (d) use(); else ask() } }} /><button type="button" className={'btn' + (d ? '' : ' primary')} data-tour="logs-words-write" disabled={busy || !text.trim()} onClick={ask}>{busy ? t('aiWriting') : t('aiWrite')}</button></div>
      <div aria-live="polite" className="stack" style={{ gap: 8 }}>
        {err && <p className="err" role="alert">{tErr(err)}</p>}
        {d && <><code className="wordsout">{d.query}</code><div className="row wrap"><span className="faint grow">{d.from ? tf('aiWordsWindow', { from: d.from, to: d.to || t('aiNow') }) : t('aiWordsSame')}</span><button type="button" className="btn primary" data-tour="logs-words-use" onClick={use}>{t('aiWordsUse')}</button></div></>}
      </div>
    </div>}
  </div>
}
