import { StrictMode, useEffect, useState } from 'react'
import { createRoot } from 'react-dom/client'
import './app.css'
import { setLang, t, useLang, type Key } from './i18n'
import { api, brand, go, useApi, useLocation, useStored } from './lib'
import { Icon, Link, Logo, Select, Toasts } from './ui'
import { Connect } from './pages/Connect'
import { Deploys, Fixes, System } from './pages/Small'
import { Incident } from './pages/Incident'
import { Login } from './pages/Login'
import { Logs } from './pages/Logs'
import { PatternPage, Patterns } from './pages/Patterns'
import { ServicePage, Services } from './pages/Services'
import { TracePage } from './pages/Trace'

const NAV: { to: string; k: Key }[] = [{ to: '/logs', k: 'logs' }, { to: '/incident', k: 'incident' }, { to: '/patterns', k: 'patterns' }, { to: '/services', k: 'services' }, { to: '/deploys', k: 'deploys' }, { to: '/fixes', k: 'fixes' }, { to: '/connect', k: 'connect' }, { to: '/system', k: 'system' }]
// Sayfa değişince seçili zaman aralığı korunur
const keep = () => { const p = new URLSearchParams(location.search), r = new URLSearchParams(); for (const k of ['from', 'to']) if (p.get(k)) r.set(k, p.get(k)!); const s = r.toString(); return s ? '?' + s : '' }

interface AuthState { brand: string; ready: boolean; setup: boolean; signedIn: boolean }

function App() {
  useLang()
  const { path } = useLocation()
  const [theme, setTheme] = useStored<'auto' | 'light' | 'dark'>('theme', 'auto')
  const [open, setOpen] = useState(false)
  const auth = useApi<AuthState>('/auth')
  const { reload } = auth
  useEffect(() => {
    const m = matchMedia('(prefers-color-scheme: dark)')
    const f = () => { document.documentElement.dataset.theme = theme === 'auto' ? (m.matches ? 'dark' : 'light') : theme; document.querySelector('meta[name=theme-color]')?.setAttribute('content', getComputedStyle(document.documentElement).getPropertyValue('--bg').trim()) }
    f(); m.addEventListener('change', f)
    return () => m.removeEventListener('change', f)
  }, [theme])
  useEffect(() => { addEventListener('signed-out', reload); return () => removeEventListener('signed-out', reload) }, [reload])
  useEffect(() => { if (auth.data?.ready !== false && !auth.error) return; const x = setInterval(reload, 2000); return () => clearInterval(x) }, [auth.data?.ready, auth.error, reload])
  useEffect(() => { if (path === '/') go('/logs', true) }, [path])
  const mark = <><Logo /><span translate="no">{brand.name}</span></>
  if (!auth.data && !auth.error) return null
  if (auth.error || !auth.data!.ready || !auth.data!.signedIn) return <Login state={auth.data} error={auth.error} onDone={reload} />
  const seg = path.split('/')[1], id = decodeURIComponent(path.split('/')[2] ?? '')
  return (
    <div className="app">
      <a className="skip" href="#main" onClick={(e) => { e.preventDefault(); document.getElementById('main')?.focus() }}>{t('skipToContent')}</a>
      <div className="topbar"><button className="btn ghost icon menu-btn" aria-label={t('menu')} aria-expanded={open} onClick={() => setOpen(!open)}><Icon n="menu" /></button><div className="brand">{mark}</div></div>
      {open && <div className="veil only-s" onClick={() => setOpen(false)} />}
      <nav className={'side' + (open ? ' open' : '')} aria-label={t('menu')}>
        <div className="brand">{mark}</div>
        {NAV.map((n) => <Link key={n.k} to={n.to + keep()} className="nav" data-tour={`nav-${n.k}`} aria-current={'/' + seg === n.to || (seg === 'traces' && n.k === 'logs') ? 'page' : undefined} onClick={() => setOpen(false)}><Icon n={n.k} />{t(n.k)}</Link>)}
        <div className="grow" />
        <div className="stack" style={{ gap: 2 }}>
          <Select icon="half" up label={t('theme')} tour="nav-theme" width="100%" value={theme} onChange={(v) => setTheme(v as typeof theme)} options={[{ value: 'auto', label: t('auto') }, { value: 'light', label: t('light') }, { value: 'dark', label: t('dark') }]} />
          <Select icon="lang" up label={t('language')} tour="nav-language" width="100%" value={document.documentElement.lang} onChange={(v) => setLang(v as 'en' | 'tr')} options={[{ value: 'en', label: 'English' }, { value: 'tr', label: 'Türkçe' }]} />
          <button className="nav quiet" data-tour="nav-sign-out" onClick={() => api('/auth/logout', { method: 'POST' }).then(reload)}><Icon n="out" />{t('signOut')}</button>
        </div>
      </nav>
      <main key={seg + id} id="main" tabIndex={-1}>
        {seg === 'incident' ? <Incident /> : seg === 'patterns' ? (id ? <PatternPage id={id} /> : <Patterns />) : seg === 'services' ? (id ? <ServicePage name={id} /> : <Services />) : seg === 'deploys' ? <Deploys /> : seg === 'fixes' ? <Fixes /> : seg === 'connect' ? <Connect /> : seg === 'system' ? <System /> : seg === 'traces' ? <TracePage id={id} /> : <Logs />}
      </main>
    </div>
  )
}

createRoot(document.getElementById('root')!).render(<StrictMode><Toasts><App /></Toasts></StrictMode>)
