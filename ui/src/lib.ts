import { createContext, useCallback, useContext, useEffect, useRef, useState, useSyncExternalStore } from 'react'

declare const __BRAND__: { name: string; slug: string; envPrefix: string; npmPrefix: string; nugetPrefix: string; pypi: string; mavenGroup: string; javaPackage: string; goModule: string; composer: string; gem: string; crate: string; published: string[] }
export const brand = __BRAND__

export type Level = 'trace' | 'debug' | 'info' | 'warn' | 'error' | 'fatal'
export interface Log {
  id: string; ts: string; level: Level; project: string; service: string; env: string; host: string; version: string; commit: string; pattern_id: string; template: string; message: string
  trace_id: string; span_id: string; exception_type: string; exception: string; source_file: string; source_line: number; source_function: string; duration_ms: number | null; attrs: Record<string, string>
}
export interface Issue { status: 'open' | 'resolved' | 'ignored'; until: string | null; assignee: string; assigneeName: string; by: string; changed: string; regressed: string | null; next: boolean }
export interface Pattern {
  project: string; issue?: Issue; env: string; service: string; pattern_id: string; template: string; level: Level; exception_type: string; source_file: string; source_line: number; source_function: string
  first_seen: string; last_seen: string; first_version: string; first_commit: string; total: string; count: string; before: string; expected: number; is_new: number; no_history: number; /** Önceki ve şimdiki pencere, eşit parçalar halinde; ilk split tanesi öncesi */ trend?: number[]; split?: number
  /** Kaynak koddaki satırın adresi ve ilk deploy'daki şüpheli commit'ler; yalnızca olay paketinde */ code_url?: string; suspects?: { sha: string; author: string; message: string; url: string; at: string; files: string[] }[]
  /** Tek hata sayılan kalıpların sayısı */ merged?: number
}
export interface Deploy { project: string; service: string; env: string; version: string; commit: string; previousVersion: string; previousCommit: string; time: string; source: string; url: string; message: string; files: string[] }
export interface Resolution { id: string; patternId: string; service: string; template: string; cause: string; fix: string; commit: string; by: string; time: string }
export interface Bucket { t: string; level: Level; n: string }
export interface Histogram { from: string; to: string; step: number; rows: Bucket[] }

export class ApiError extends Error {
  status: number
  position?: number
  constructor(status: number, message: string, position?: number) { super(message); this.status = status; this.position = position }
}

/** Bakılan proje; boşsa hepsi. `in` yalnızca açık sayfaya aittir (bildirimden ya da başka projedeki kayıttan gelinmiştir), `project` sayfadan sayfaya taşınır. */
export const scope = () => { const p = new URLSearchParams(location.search), v = p.get('in') ?? p.get('project') ?? ''; return v === '*' ? '' : v }
// Bu uçlarda proje isteğin içinde açıkça yazılır; seçili proje sessizce karışmaz
const OWN = /^\/(auth|me|users|roles|sso|scim|settings|backups|channels|keys|projects|rules|heartbeats|uptime|slos|silences|reports|trackers|processing|logs\/purge)\b/

export async function api<T>(path: string, init?: { method?: string; body?: unknown; signal?: AbortSignal }): Promise<T> {
  let r: Response
  const s = OWN.test(path) || /[?&]project=/.test(path) ? '' : scope()
  try {
    r = await fetch('/api' + path, { method: init?.method ?? 'GET', signal: init?.signal, headers: { ...(init?.body ? { 'content-type': 'application/json' } : {}), ...(s ? { 'x-project': s } : {}) }, body: init?.body ? JSON.stringify(init.body) : undefined })
  } catch (e) {
    if ((e as Error).name === 'AbortError') throw e
    throw new ApiError(0, 'offline')
  }
  if (r.status === 401 && !path.startsWith('/auth')) window.dispatchEvent(new Event('signed-out'))
  const text = await r.text()
  let data: unknown
  try { data = text ? JSON.parse(text) : undefined } catch { data = undefined }
  if (!r.ok) { const d = data as { error?: string; position?: number } | undefined; throw new ApiError(r.status, d?.error ?? `http_${r.status}`, d?.position) }
  return data as T
}

/** Yolu değişince yeniden yükler, eski isteği iptal eder. Yeni veri gelene kadar eskisi ekranda kalır. */
export function useApi<T>(path: string | null, every = 0) {
  const [s, set] = useState<{ data?: T; error?: ApiError; loading: boolean }>({ loading: path !== null })
  const [n, bump] = useState(0), project = useScope()
  const quiet = useRef(false), busy = useRef(false)
  useEffect(() => {
    if (path === null) { set({ loading: false }); return }
    const c = new AbortController()
    if (!quiet.current) set((x) => ({ ...x, loading: true, error: undefined }))
    quiet.current = false; busy.current = true
    api<T>(path, { signal: c.signal }).finally(() => { if (!c.signal.aborted) busy.current = false }).then((data) => set({ data, loading: false }), (error) => { if (error.name !== 'AbortError') set((x) => ({ data: x.data, error, loading: false })) })
    return () => c.abort()
  }, [path, n, project])
  useEffect(() => {
    if (!every || path === null) return
    const t = setInterval(() => { if (!document.hidden && !busy.current) { quiet.current = true; bump((x) => x + 1) } }, every)
    return () => clearInterval(t)
  }, [every, path])
  return { ...s, reload: useCallback(() => bump((x) => x + 1), []) }
}

// ---- adres çubuğu tek durum kaynağıdır: her görünüm bağlantı olarak paylaşılabilir
const listeners = new Set<() => void>()
const notify = () => listeners.forEach((l) => l())
window.addEventListener('popstate', notify)
/** Bakılan proje bağlantılarda korunur. Adresinde proje yazan bağlantı kendininkini kullanır; `in=` boşsa atılır. */
export function carry(url: string) {
  const u = new URL(url, location.origin), here = new URLSearchParams(location.search)
  if (!u.searchParams.has('in') && !u.searchParams.has('project')) for (const k of ['in', 'project']) { const v = here.get(k); if (v) u.searchParams.set(k, v) }
  for (const k of ['in', 'project']) if (u.searchParams.get(k) === '') u.searchParams.delete(k)
  return u.pathname + u.search
}
export const go = (url: string, replace = false) => push(carry(url), replace)
function push(url: string, replace = false) { if (url === location.pathname + location.search) return; history[replace ? 'replaceState' : 'pushState'](null, '', url); notify(); if (!replace && !url.startsWith(location.pathname + '?')) document.querySelector('main')?.scrollTo(0, 0) }
export function useLocation() {
  const url = useSyncExternalStore((f) => { listeners.add(f); return () => listeners.delete(f) }, () => location.pathname + location.search)
  const u = new URL(url, location.origin)
  return { path: u.pathname, params: u.searchParams }
}
export function setParams(change: Record<string, string | null | undefined>, replace = false) {
  const p = new URLSearchParams(location.search)
  for (const [k, v] of Object.entries(change)) if (v) p.set(k, v); else p.delete(k)
  const s = p.toString()
  push(location.pathname + (s ? '?' + s : ''), replace)
}
export const useScope = () => useSyncExternalStore((f) => { listeners.add(f); return () => listeners.delete(f) }, scope)
export const qs = (o: Record<string, string | number | null | undefined>) => { const p = new URLSearchParams(); for (const [k, v] of Object.entries(o)) if (v !== null && v !== undefined && v !== '') p.set(k, String(v)); const s = p.toString(); return s ? '?' + s : '' }
export function useRange(fallback = '1h') { const { params } = useLocation(); return { from: params.get('from') ?? fallback, to: params.get('to') ?? '' } }

export function useMedia(q: string) {
  const [on, set] = useState(() => matchMedia(q).matches)
  useEffect(() => { const m = matchMedia(q), f = () => set(m.matches); f(); m.addEventListener('change', f); return () => m.removeEventListener('change', f) }, [q])
  return on
}
export function useStored<T>(key: string, initial: T): [T, (v: T) => void] {
  const [v, set] = useState<T>(() => { try { const s = localStorage.getItem(key); return s ? JSON.parse(s) : initial } catch { return initial } })
  return [v, (x) => { set(x); try { localStorage.setItem(key, JSON.stringify(x)) } catch { /* gizli sekme */ } }]
}

/** Arama dilinde güvenli değer: boşluk veya özel karakter varsa tırnaklanır. */
export const quote = (v: string) => (/^[\p{L}\p{N}_.\-/]+$/u.test(v) ? v : `"${v.replace(/[\\"]/g, '\\$&')}"`)
/** En dıştaki "and" ile bağlı koşullar; en dışta "or" varsa sorgu tek koşul sayılır. Tırnak ve parantez içine bakılmaz. */
export function conditions(q: string): string[] {
  const out: string[] = []; let depth = 0, from = 0
  for (const m of q.matchAll(/"(?:\\.|[^"\\])*"?|[()]|(?<![\p{L}\p{N}_.\-/])(?:and|or)(?![\p{L}\p{N}_.\-/])/giu)) {
    const x = m[0].toLowerCase()
    if (x === '(') depth++
    else if (x === ')') depth--
    else if (!depth && x === 'or') return [q.trim()]
    else if (!depth && x === 'and') { out.push(q.slice(from, m.index).trim()); from = m.index + 3 }
  }
  return [...out, q.slice(from).trim()].filter(Boolean)
}
const spaced = (f: string) => f.replace(/\s*(!?=)\s*/, ' $1 '), sameFilter = (a: string, b: string) => spaced(a) === spaced(b)
export const hasFilter = (q: string, f: string) => conditions(q).some((x) => sameFilter(x, f))
/** "a = b" ile "a != b", "has(a)" ile "not has(a)" birbirinin tersidir. */
const opposite = (f: string) => { const m = /^([^\s!="()]+) (!?=) /.exec(f); return m ? `${m[1]} ${m[2] === '=' ? '!=' : '='} ${f.slice(m[0].length)}` : f.startsWith('not has(') ? f.slice(4) : f.startsWith('has(') ? `not ${f}` : '' }
/** Sorguda zaten olan koşul ikinci kez eklenmez; tersi varsa onun yerine geçer. */
export const addFilter = (q0: string, f: string) => { const no = opposite(f), q = no && hasFilter(q0, no) ? removeFilter(q0, no) : q0, l = conditions(q); return !l.length ? f : l.some((x) => sameFilter(x, f)) ? q.trim() : l.length === 1 && /\bor\b/i.test(q) ? `(${q.trim()}) and ${f}` : `${q.trim()} and ${f}` }
/** Varsa çıkarır, yoksa ekler. */
export const toggleFilter = (q: string, f: string) => (hasFilter(q, f) ? removeFilter(q, f) : addFilter(q, f))
export const removeFilter = (q: string, f: string) => conditions(q).filter((x) => !sameFilter(x, f)).join(' and ')
/** Sorgudaki hariç tutmalar: alan, değer ve koşulun kendisi. Değeri boş olan, alanı olmayan satırları dışarıda bırakır. */
export function exclusions(q: string): { k: string; v: string; f: string }[] {
  return conditions(q).flatMap((f) => {
    const m = /^([\p{L}_@][\p{L}\p{N}_.\-]*)\s*!=\s*(?:"((?:\\.|[^"\\])*)"|([^\s"()]+))$/u.exec(f), h = /^has\(([^()]+)\)$/.exec(f)
    return m ? [{ k: m[1], v: m[2]?.replace(/\\(.)/g, '$1') ?? m[3], f }] : h ? [{ k: h[1], v: '', f }] : []
  })
}
/** Tarayıcı panoyu yalnızca https ve localhost'ta açar; iç ağda http ile kurulan sunucuda eski yola düşülür. */
export async function copy(text: string) {
  if (navigator.clipboard) try { return await navigator.clipboard.writeText(text) } catch { /* izin yok: eski yol */ }
  const x = document.createElement('textarea'), was = document.activeElement as HTMLElement | null
  x.value = text; x.style.cssText = 'position:fixed;opacity:0'; document.body.append(x); x.select()
  const ok = document.execCommand('copy'); x.remove(); was?.focus()
  if (!ok) throw new Error('copy failed')
}
export interface Project { id: string; name: string; description: string; created: string; isDefault: boolean; keys: number; roles: number }
/** Kişinin görebildiği projeler. Tek proje varken arayüz projeden hiç söz etmez. */
export const ProjectsCtx = createContext<{ all: Project[]; many: boolean; reload: () => void }>({ all: [], many: false, reload: () => {} })
export const useProjects = () => useContext(ProjectsCtx)
