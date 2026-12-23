import { useEffect, useState } from 'react'
import { whereTo, inside, type AiInfo } from '../ai'
import { num, t, tErr, tf, tOr } from '../i18n'
import { api, useApi, type ApiError } from '../lib'
import { send, useAct, useCan } from '../me'
import { Bar, Empty, Err, Field, Head, InfoTip, Segments, Switch, useToast } from '../ui'
import { NumField } from './Places'

interface Form { provider: AiInfo['provider']; url: string; key: string; model: string; userLimit: string; totalLimit: string; auto: boolean; autoLimit: string }
interface N { requests: number; calls: number; input: number; output: number }
interface Used { days: number; byDay: { day: string; n: N }[]; byUser: { id: string; name: string; n: N }[]; byKind: { kind: string; n: N }[] }
const EXAMPLES = [['OpenAI', 'https://api.openai.com/v1'], ['Ollama', 'http://localhost:11434/v1'], ['LM Studio', 'http://localhost:1234/v1'], ['vLLM', 'http://localhost:8000/v1']]
const DEFAULT_MODEL = 'claude-opus-5-6'

export function AiSettings() {
  const r = useApi<AiInfo>('/ai/settings'), can = useCan(), toast = useToast(), act = useAct(), [v, setV] = useState<Form>(), [test, setTest] = useState<{ busy: boolean; ok?: boolean; tools?: boolean; ms?: number; error?: string }>()
  const d = r.data, first = (x: AiInfo): Form => ({ provider: x.provider, url: x.url ?? '', key: '', model: x.model, userLimit: String(x.userLimit), totalLimit: String(x.totalLimit), auto: x.auto, autoLimit: String(x.autoLimit) })
  useEffect(() => { if (d) setV(first(d)) }, [d])
  const set = (x: Partial<Form>) => { setV({ ...v!, ...x }); setTest(undefined) }
  if (!v || !d) return <><Head title={t('aiPage')} />{r.error ? <Err e={r.error} retry={r.reload} /> : <Bar on />}</>
  const local = v.provider === 'compatible', fixed = d.fromEnvironment && d.provider === 'compatible', moved = v.provider !== d.provider || (local && v.url.trim().replace(/\/+$/, '') !== (d.url ?? '')), envKey = d.fromEnvironment && !moved
  // Sağlayıcı ya da adres değiştiyse kayıtlı anahtar oraya gitmez: yazılmadıysa boş gönderilir
  const body = (key = v.key.trim() || (moved ? '' : null)) => ({ provider: v.provider, url: local ? v.url.trim() : null, key, model: v.model.trim(), userLimit: Number(v.userLimit || 0), totalLimit: Number(v.totalLimit || 0), auto: v.auto, autoLimit: Number(v.autoLimit || 0) })
  const same = JSON.stringify(v) === JSON.stringify(first(d)), full = local ? !!v.url.trim() && !!v.model.trim() : !!v.key.trim() || (!moved && d.hasKey)
  const save = (key?: string) => act.run(async () => { await send('PUT', '/ai/settings', body(key)); toast(t('saved')); r.reload() })
  const check = async () => { setTest({ busy: true }); try { setTest({ busy: false, ...(await api<{ ok: boolean; tools?: boolean; ms: number; error?: string }>('/ai/test', { method: 'POST', body: body() })) }) } catch (e) { setTest({ busy: false, ok: false, error: (e as ApiError).message }) } }
  let host = ''
  try { host = local ? new URL(v.url).hostname : 'api.anthropic.com' } catch { /* adres daha yazılıyor */ }
  return <>
    <Head title={t('aiPage')} tip={t('aiPageTip')}><button className="btn primary" data-tour="ai-save" disabled={act.busy || same || (local && (!v.url.trim() || !v.model.trim()))} onClick={() => save()}>{t('save')}</button></Head>
    {act.err && <Err e={act.err} />}
    <div className="half" data-tour-scope="ai-form">
      <div className="card"><header><h2>{t('aiProvider')}</h2></header><div className="body stack">
        {!fixed && <div className="field"><Segments label={t('aiProvider')} tour="ai-provider" value={v.provider} onChange={(p) => set({ provider: p as Form['provider'], key: '', url: p === d.provider ? (d.url ?? '') : '', model: p === d.provider ? d.model : p === 'anthropic' ? DEFAULT_MODEL : '' })} items={[{ id: 'anthropic', label: 'Anthropic' }, { id: 'compatible', label: t('aiCompatible') }]} /></div>}
        {local && <><Field label={t('aiUrl')} tip={t('aiUrlTip')}>{(id) => <input id={id} className="input mono" type="url" data-tour="ai-url" spellCheck={false} autoComplete="off" disabled={fixed} placeholder="http://localhost:11434/v1" value={v.url} onChange={(e) => set({ url: e.target.value })} />}</Field>
          {!fixed && <div className="row wrap" style={{ gap: 6 }}>{EXAMPLES.map(([n, u]) => <button key={n} type="button" className="btn small" onClick={() => set({ url: u })}>{n}</button>)}</div>}</>}
        {envKey ? <p className="soft" role="status">{t('aiEnv')}</p> : <Field label={local ? t('aiKeyOptional') : t('aiKey')} tip={t('aiKeyTip')}>{(id) => <input id={id} className="input mono" type="password" autoComplete="off" data-tour="ai-key" placeholder={d.hasKey && !moved ? `${t('aiKeep')} (${d.hint || '…'})` : local ? '' : 'sk-ant-…'} value={v.key} onChange={(e) => set({ key: e.target.value })} />}</Field>}
        {moved && d.hasKey && <p className="faint small">{t('aiKeyMoved')}</p>}
        <Field label={t('aiModel')} tip={local ? t('aiModelTip') : t('aiRetention')}>{(id) => <input id={id} className="input mono" data-tour="ai-model" spellCheck={false} autoComplete="off" placeholder={local ? 'qwen3:14b' : DEFAULT_MODEL} value={v.model} onChange={(e) => set({ model: e.target.value })} />}</Field>
        <div className="row wrap"><button type="button" className="btn" data-tour="ai-test" disabled={!full || test?.busy} onClick={check}>{test?.busy ? t('aiTesting') : t('aiTest')}</button>{d.hasKey && !envKey && !moved && <button type="button" className="btn" data-tour-act="never" disabled={act.busy} onClick={() => save('')}>{t('aiRemove')}</button>}</div>
        <div aria-live="polite">{test && !test.busy && (test.ok ? <div className={'note' + (test.tools ? '' : ' warn')}>{test.tools ? tf('aiTestOk', { ms: num(test.ms!) }) : t('aiTestNoTools')}</div> : <div className="note bad">{tErr({ message: test.error! })}</div>)}</div>
      </div></div>
      <div className="col">
        <div className="card"><header><h2>{t('aiWhatLeaves')}</h2></header><div className="body stack">
          {host && <p><b>{whereTo(host)}</b></p>}
          <ul className="plainlist"><li>{t('aiLeaves1')}</li><li>{t('aiLeaves2')}</li><li>{t('aiLeaves3')}</li><li>{t('aiLeaves4')}</li></ul>
          {host && !inside(host) && <p className="soft">{t('aiLocalHint')}</p>}</div></div>
        <div className="card"><header><div className="row"><InfoTip text={t('aiLimitsTip')} /><h2>{t('aiLimits')}</h2></div></header><div className="body stack">
          <div className="pair even"><NumField label={t('aiUserLimit')} tour="ai-user-limit" value={v.userLimit} onChange={(userLimit) => set({ userLimit })} /><NumField label={t('aiTotalLimit')} tour="ai-total-limit" value={v.totalLimit} onChange={(totalLimit) => set({ totalLimit })} /></div>
          <p className="faint small">{d.totalLimit > 0 ? tf('aiToday', { n: num(d.allToday), max: num(d.totalLimit) }) : tf('aiTodayFree', { n: num(d.allToday) })}</p>
          <Switch label={t('aiAuto')} tip={t('aiAutoTip')} tour="ai-auto" on={v.auto} onChange={(auto) => set({ auto })} />
          {v.auto && <NumField label={t('aiAutoLimit')} tour="ai-auto-limit" value={v.autoLimit} onChange={(autoLimit) => set({ autoLimit })} />}</div></div>
      </div>
    </div>
    {can('settings.manage') && <Usage />}
  </>
}

function Usage() {
  const r = useApi<Used>('/ai/usage?days=30'), d = r.data
  const cells = (n: N) => <><td className="num">{num(n.requests)}</td><td className="num">{num(n.calls)}</td><td className="num">{num(n.input)}</td><td className="num">{num(n.output)}</td></>
  const table = (head: string, rows: { id: string; label: string; n: N }[]) => <div className="card"><div className="scroll"><table><thead><tr><th>{head}</th><th className="num">{t('aiRequests')}</th><th className="num">{t('aiCalls')}</th><th className="num">{t('aiInput')}</th><th className="num">{t('aiOutput')}</th></tr></thead><tbody>{rows.map((x) => <tr key={x.id}><td>{x.label}</td>{cells(x.n)}</tr>)}</tbody></table></div></div>
  return <div className="stack">
    <div className="row"><InfoTip text={t('aiUsageTip')} /><h2>{t('aiUsage')}</h2></div>
    {r.error && <Err e={r.error} retry={r.reload} />}<Bar on={r.loading && !d} />
    {d && (d.byDay.length === 0 ? <div className="card"><Empty title={t('aiNoUsage')} text={t('aiNoUsageText')} /></div> : <>
      <div className="half">{table(t('aiKind'), d.byKind.map((x) => ({ id: x.kind, label: tOr(`aiKind.${x.kind}`, x.kind), n: x.n })))}{table(t('aiPerson'), d.byUser.map((x) => ({ id: x.id, label: x.id ? x.name : t('aiKind.auto'), n: x.n })))}</div>
      {table(t('aiDay'), [...d.byDay].reverse().map((x) => ({ id: x.day, label: new Date(x.day + 'T00:00:00').toLocaleDateString(document.documentElement.lang || undefined, { day: 'numeric', month: 'long' }), n: x.n })))}</>)}
  </div>
}
