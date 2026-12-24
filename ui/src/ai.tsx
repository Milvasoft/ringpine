import { Fragment, type ReactNode } from 'react'
import { t, tf, type Key } from './i18n'
import { ApiError, scope, useApi } from './lib'
import { useCan } from './me'
import { Code, Link } from './ui'

export interface AiInfo { hasKey: boolean; ready: boolean; fromEnvironment: boolean; model: string; hint: string; provider: 'anthropic' | 'compatible'; host: string; url: string | null; userLimit: number; totalLimit: number; auto: boolean; autoLimit: number; usedToday: number; allToday: number }
export const useAi = () => { const can = useCan(); return useApi<AiInfo>(can('ai.use') ? '/ai/settings' : null) }

/** Adres bu ağın içinde mi? Emin olunamayan ad dışarıda sayılır. */
export const inside = (host: string) => /^(localhost|\[?::1\]?|127\.\d+\.\d+\.\d+|10\.\d+\.\d+\.\d+|192\.168\.\d+\.\d+|172\.(1[6-9]|2\d|3[01])\.\d+\.\d+|[a-z0-9_-]+|.+\.(local|internal|lan|localhost))$/i.test(host)
/** Verinin nereye gittiğini söyleyen cümle. */
export const whereTo = (host: string) => tf(inside(host) ? 'aiStaysInside' : 'aiGoesTo', { host })

/** Olay akışı okur; her olay için `on` çağrılır. */
export async function stream(path: string, body: unknown, signal: AbortSignal, on: (m: Record<string, any>) => void) {
  const s = scope()
  const r = await fetch('/api' + path, { method: 'POST', signal, headers: { 'content-type': 'application/json', ...(s ? { 'x-project': s } : {}) }, body: JSON.stringify(body) })
  if (r.status === 401) window.dispatchEvent(new Event('signed-out'))
  if (!r.ok || !r.body) throw new ApiError(r.status, ((await r.json().catch(() => null)) as { error?: string } | null)?.error ?? 'ai_failed')
  const reader = r.body.pipeThrough(new TextDecoderStream()).getReader()
  let buf = ''
  for (;;) {
    const { done, value } = await reader.read()
    if (done) return
    buf += value
    const parts = buf.split('\n\n'); buf = parts.pop()!
    for (const p of parts) if (p.startsWith('data: ')) on(JSON.parse(p.slice(6)))
  }
}

export const place: Record<string, (id: string) => string> = { log: (id) => `/logs?q=${encodeURIComponent('id = ' + id)}&from=30d`, trace: (id) => `/traces/${encodeURIComponent(id)}`, pattern: (id) => `/patterns/${encodeURIComponent(id)}` }
const INLINE = /`([^`\n]+)`|\*\*([^*\n]+)\*\*|\[(log|trace|pattern):([A-Za-z0-9_-]{1,64})\]/g

/**
 * Modelin cevabı: sınırlı markdown, yalnızca React öğeleri. Resim, HTML ve dış bağlantı hiç üretilmez; loglara
 * yerleştirilmiş bir adres buradan dışarı istek attıramaz. Kaynaklara, yalnızca sunucu doğruladıysa bağlantı verilir.
 */
export function Answer({ text, cites, onGo }: { text: string; cites?: string[]; onGo?: () => void }) {
  const inline = (s: string): ReactNode[] => {
    const out: ReactNode[] = []
    let at = 0
    for (const m of s.matchAll(INLINE)) {
      out.push(s.slice(at, m.index))
      if (m[1]) out.push(<code key={m.index}>{m[1]}</code>)
      else if (m[2]) out.push(<b key={m.index}>{inline(m[2])}</b>)
      else { const label = `${t(`aiCite.${m[3]}` as Key)} ${m[4].length > 10 ? '…' + m[4].slice(-6) : m[4]}`; out.push(cites?.includes(`${m[3]}:${m[4]}`) ? <Link key={m.index} className="cite" to={place[m[3]](m[4])} onClick={onGo}>{label}</Link> : <span key={m.index} className="cite off">{label}</span>) }
      at = m.index + m[0].length
    }
    out.push(s.slice(at))
    return out
  }
  const out: ReactNode[] = [], lines = text.replace(/\r/g, '').split('\n')
  for (let i = 0; i < lines.length; ) {
    const l = lines[i]
    if (/^\s*```/.test(l)) { const from = ++i; while (i < lines.length && !/^\s*```/.test(lines[i])) i++; out.push(<Code key={from} text={lines.slice(from, i++).join('\n')} />); continue }
    if (!l.trim()) { i++; continue }
    const head = /^\s*#{1,6}\s+(.*)/.exec(l)
    if (head) { out.push(<h3 key={i}>{inline(head[1].replace(/\*\*/g, ''))}</h3>); i++; continue }
    const item = /^\s*([-*•]|\d+[.)])\s+/, first = item.exec(l), from = i
    if (first) {
      const rows: string[] = []
      while (i < lines.length && lines[i].trim() && (item.test(lines[i]) || (/^\s{2,}/.test(lines[i]) && !/^\s*```/.test(lines[i])))) { if (item.test(lines[i])) rows.push(lines[i].replace(item, '')); else rows[rows.length - 1] += ' ' + lines[i].trim(); i++ }
      const L = /\d/.test(first[1]) ? 'ol' : 'ul'
      out.push(<L key={from} start={L === 'ol' ? parseInt(first[1]) : undefined}>{rows.map((r, n) => <li key={n}>{inline(r)}</li>)}</L>)
      continue
    }
    while (i < lines.length && lines[i].trim() && !/^\s*(```|#{1,6}\s)/.test(lines[i]) && (i === from || !item.test(lines[i]))) i++
    out.push(<p key={from}>{lines.slice(from, i).map((x, n) => <Fragment key={n}>{n > 0 && <br />}{inline(x)}</Fragment>)}</p>)
  }
  return <div className="aitext">{out}</div>
}
