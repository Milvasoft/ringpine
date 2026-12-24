import { useSyncExternalStore } from 'react'
import en, { type Dict, type Key } from './lang/en'
export type { Key } from './lang/en'

export type Lang = 'en' | 'tr' | 'zh' | 'fr'
export const LANGS: { id: Lang; name: string; short: string; loc: string; html: string }[] = [
  { id: 'en', name: 'English', short: 'EN', loc: 'en-GB', html: 'en' }, { id: 'tr', name: 'Türkçe', short: 'TR', loc: 'tr-TR', html: 'tr' }, { id: 'zh', name: '简体中文', short: '中文', loc: 'zh-CN', html: 'zh-Hans' }, { id: 'fr', name: 'Français', short: 'FR', loc: 'fr-FR', html: 'fr' },
]
// İngilizce hep yüklüdür; diğerleri seçilince iner
const PACKS: Record<Exclude<Lang, 'en'>, () => Promise<{ default: Dict }>> = { tr: () => import('./lang/tr'), zh: () => import('./lang/zh'), fr: () => import('./lang/fr') }

const listeners = new Set<() => void>()
const known = (l: string | null) => LANGS.find((x) => x.id === l)?.id
let lang: Lang = 'en', D: Dict = en, wanted: Lang = 'en'
export async function setLang(l: Lang) {
  wanted = l
  const d = l === 'en' ? en : (await PACKS[l]()).default
  if (wanted !== l) return // bu arada başka dil seçildi
  lang = l; D = d
  try { localStorage.setItem('lang', l) } catch { /* gizli sekme */ }
  document.documentElement.lang = LANGS.find((x) => x.id === l)!.html
  listeners.forEach((f) => f())
}
/** Seçilmiş dil, yoksa tarayıcının dillerinden bilinen ilki. Dosyası inemezse İngilizce açılır. */
export const loadLang = () => { let saved: string | null = null; try { saved = localStorage.getItem('lang') } catch { /* gizli sekme */ } return setLang(known(saved) ?? navigator.languages.map((x) => known(x.slice(0, 2).toLowerCase())).find(Boolean) ?? 'en').catch(() => setLang('en')) }
export const useLang = () => useSyncExternalStore((f) => { listeners.add(f); return () => listeners.delete(f) }, () => lang)
export const t = (k: Key) => D[k]
export const tf = (k: Key, v: Record<string, string | number>) => t(k).replace(/\{(\w+)\}/g, (_, n: string) => String(v[n] ?? ''))
export const tErr = (e: { message: string }) => { const k = `err.${e.message}`; return k in D ? t(k as Key) : e.message }
/** Sunucudan gelen ada göre metin; bilinmeyen ad olduğu gibi görünür. */
export const tOr = (k: string, other: string) => (k in D ? t(k as Key) : other)

const loc = () => LANGS.find((x) => x.id === lang)!.loc
export const low = (s: string) => s.toLocaleLowerCase(loc())
export const num = (n: number | string) => new Intl.NumberFormat(loc(), { maximumFractionDigits: 1 }).format(Number(n))
/** Küçük sayılarda ayrıntıyı korur: 0,042 "0" olmaz. */
export const fine = (n: number) => new Intl.NumberFormat(loc(), Math.abs(n) < 10 ? { maximumSignificantDigits: 3 } : { maximumFractionDigits: 1 }).format(n)
export const short = (n: number | string) => new Intl.NumberFormat(loc(), { notation: 'compact', maximumFractionDigits: 1 }).format(Number(n))
export const percent = (n: number, digits = 1) => new Intl.NumberFormat(loc(), { style: 'percent', maximumFractionDigits: digits }).format(n)
export const sizes = () => (lang === 'fr' ? ['o', 'Ko', 'Mo', 'Go', 'To', 'Po'] : ['B', 'KB', 'MB', 'GB', 'TB', 'PB'])
export const bytes = (n: number | string) => { let v = Number(n), i = 0; const u = sizes(); while (v >= 1000 && i < 5) { v /= 1000; i++ } return `${num(v)} ${u[i]}` }
/** Bellek 1024'lük katlarla söylenir: 16 GB takılı makine 17,2 GB görünmesin. */
export const memory = (n: number | string) => { let v = Number(n), i = 0; const u = sizes(); while (v >= 1024 && i < 5) { v /= 1024; i++ } return `${num(v)} ${u[i]}` }
export const clock = (s: string, ms = true) => { const d = new Date(s); return d.toLocaleTimeString(loc(), { hourCycle: 'h23', hour: '2-digit', minute: '2-digit', second: '2-digit' }) + (ms ? '.' + String(d.getMilliseconds()).padStart(3, '0') : '') }
export const date = (s: string) => new Date(s).toLocaleDateString(loc(), { day: 'numeric', month: 'short', year: 'numeric' })
export const day = (s: string) => new Date(s).toLocaleDateString(loc(), { day: 'numeric', month: 'short' })
export const when = (s: string) => new Date(s).toLocaleString(loc(), { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
export const ago = (s: string) => { const sec = (Date.now() - new Date(s).getTime()) / 1000; const f = new Intl.RelativeTimeFormat(loc(), { numeric: 'auto', style: 'short' }); return sec < 60 ? f.format(-Math.max(0, Math.round(sec)), 'second') : sec < 3600 ? f.format(-Math.round(sec / 60), 'minute') : sec < 86400 ? f.format(-Math.round(sec / 3600), 'hour') : f.format(-Math.round(sec / 86400), 'day') }
export const lasting = (ms: number) => { const m = Math.round(ms / 60e3), u = (n: number, unit: string) => new Intl.NumberFormat(loc(), { style: 'unit', unit, unitDisplay: 'long' }).format(n); return ms < 90e3 ? u(Math.max(1, Math.round(ms / 1000)), 'second') : m < 90 ? u(m, 'minute') : m < 2880 ? u(Math.round(m / 60), 'hour') : u(Math.round(m / 1440), 'day') }
/** "20 dakika": arayüz dilinde ölçü. */
export const unit = (n: number, u: 'second' | 'minute' | 'hour' | 'day') => new Intl.NumberFormat(loc(), { style: 'unit', unit: u, unitDisplay: 'long' }).format(n)
