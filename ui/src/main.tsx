import { StrictMode, useEffect, useState } from 'react'
import { createRoot } from 'react-dom/client'
import './app.css'
import { AccountMenu, Bell, BellHost } from './Account'
import { loadLang, t, useLang, type Key } from './i18n'
import { api, brand, go, ProjectsCtx, scope, setParams, useApi, useLocation, useProjects, useStored, type Project } from './lib'
import { MeCtx, type AuthState } from './me'
import { Empty, Icon, Link, Logo, Select, Toasts } from './ui'
import { Alerts } from './pages/Alerts'
import { Connect } from './pages/Connect'
import { DashboardPage, Dashboards } from './pages/Dashboards'
import { Deploys, Fixes, System } from './pages/Small'
import { Incident } from './pages/Incident'
import { Login, MustChange } from './pages/Login'
import { Logs } from './pages/Logs'
import { PatternPage, Patterns } from './pages/Patterns'
import { Profile } from './pages/Profile'
import { Settings, settingsPerms } from './pages/Settings'
import { ServicePage, Services } from './pages/Services'
import { TracePage } from './pages/Trace'
import { Traces } from './pages/Traces'

// need: biri yeterlidir; boşsa herkese açıktır
const NAV: { to: string; k: Key; need: string[] }[] = [{ to: '/logs', k: 'logs', need: ['logs.read'] }, { to: '/traces', k: 'traces', need: ['logs.read'] }, { to: '/incident', k: 'incident', need: ['logs.read'] }, { to: '/patterns', k: 'patterns', need: ['logs.read'] }, { to: '/services', k: 'services', need: ['logs.read'] }, { to: '/dashboards', k: 'dashboards', need: ['logs.read'] }, { to: '/deploys', k: 'deploys', need: ['logs.read'] }, { to: '/fixes', k: 'fixes', need: ['logs.read'] }, { to: '/alerts', k: 'alerts', need: ['logs.read'] }, { to: '/connect', k: 'connect', need: [] }, { to: '/system', k: 'system', need: ['system.read'] }, { to: '/settings', k: 'settings', need: settingsPerms }]
// Sayfa değişince seçili zaman aralığı ve proje korunur
const keep = () => { const p = new URLSearchParams(location.search), r = new URLSearchParams({ in: '' }); for (const k of ['from', 'to', 'project']) if (p.get(k)) r.set(k, p.get(k)!); return '?' + r }

function ProjectSwitch() {
  const { all, many } = useProjects(), { params } = useLocation(), now = scope()
  if (!many && !now) return null
  // Süzgeçteki servis başka projede olmayabilir
  return <div className="projectpick"><Select label={t('project')} tour="nav-project" width="100%" value={now} onChange={(v) => setParams({ project: v, in: null, service: null, env: null, within: null, cursor: null, ...(params.get('live') ? { live: null } : {}) })} options={[{ value: '', label: t('allProjects') }, ...all.map((p) => ({ value: p.id, label: p.name }))]} /></div>
}

function App() {
  useLang()
  const { path } = useLocation()
  const [theme, setTheme] = useStored<'auto' | 'light' | 'dark'>('theme', 'auto')
  const [open, setOpen] = useState(false)
  const auth = useApi<AuthState>('/auth')
  const { reload } = auth
  const projects = useApi<Project[]>(auth.data?.signedIn && !auth.data.user?.mustChange ? '/projects' : null), all = projects.data ?? []
  useEffect(() => {
    const m = matchMedia('(prefers-color-scheme: dark)')
    const f = () => { document.documentElement.dataset.theme = theme === 'auto' ? (m.matches ? 'dark' : 'light') : theme; document.querySelector('meta[name=theme-color]')?.setAttribute('content', getComputedStyle(document.documentElement).getPropertyValue('--bg').trim()) }
    f(); m.addEventListener('change', f)
    return () => m.removeEventListener('change', f)
  }, [theme])
  useEffect(() => { addEventListener('signed-out', reload); return () => removeEventListener('signed-out', reload) }, [reload])
  useEffect(() => { if (auth.data?.ready !== false && !auth.error) return; const x = setInterval(reload, 2000); return () => clearInterval(x) }, [auth.data?.ready, auth.error, reload])
  const mark = <><Logo /><span translate="no">{brand.name}</span></>
  if (!auth.data && !auth.error) return null
  if (auth.error || !auth.data!.ready || !auth.data!.signedIn) return <Login state={auth.data} error={auth.error} onDone={reload} />
  const me = auth.data!.user!, out = () => api('/auth/logout', { method: 'POST' }).then(reload)
  if (me.mustChange) return <MustChange onDone={reload} onSignOut={out} />
  const nav = NAV.filter((n) => !n.need.length || n.need.some((p) => me.permissions.includes(p))), logs = me.permissions.includes('logs.read')
  if (path === '/') { queueMicrotask(() => go(nav[0].to, true)); return null }
  const seg = path.split('/')[1], id = decodeURIComponent(path.split('/')[2] ?? '')
  const known = NAV.find((n) => n.to === '/' + seg), allowed = !known || nav.includes(known)
  return (
    <MeCtx.Provider value={{ me, sso: auth.data!.sso, reload }}><ProjectsCtx.Provider value={{ all, many: all.length > 1, reload: projects.reload }}><BellHost on={logs}><div className="app">
      <a className="skip" href="#main" onClick={(e) => { e.preventDefault(); document.getElementById('main')?.focus() }}>{t('skipToContent')}</a>
      <div className="topbar"><button className="btn ghost icon menu-btn" aria-label={t('menu')} aria-expanded={open} onClick={() => setOpen(!open)}><Icon n="menu" /></button><div className="brand grow">{mark}</div><Bell className="btn ghost icon" /></div>
      {open && <div className="veil only-s" onClick={() => setOpen(false)} />}
      <nav className={'side' + (open ? ' open' : '')} aria-label={t('menu')}>
        <div className="brand">{mark}</div>
        <ProjectSwitch />
        {nav.map((n) => <Link key={n.k} to={n.to + keep()} className="nav" data-tour={`nav-${n.k}`} aria-current={'/' + seg === n.to ? 'page' : undefined} onClick={() => setOpen(false)}><Icon n={n.k} />{t(n.k)}</Link>)}
        <div className="grow" />
        <Bell className="nav quiet" />
        <AccountMenu theme={theme} setTheme={setTheme} onSignOut={out} />
      </nav>
      <main key={seg === 'settings' ? seg : seg + id} id="main" tabIndex={-1}>
        {!allowed ? <div className="page"><div className="card"><Empty title={t('err.forbidden')} text={t('forbiddenText')} /></div></div> : seg === 'alerts' ? <Alerts /> : seg === 'settings' ? <Settings id={id} /> : seg === 'profile' ? <Profile /> : seg === 'incident' ? <Incident /> : seg === 'patterns' ? (id ? <PatternPage id={id} /> : <Patterns />) : seg === 'services' ? (id ? <ServicePage name={id} /> : <Services />) : seg === 'deploys' ? <Deploys /> : seg === 'fixes' ? <Fixes /> : seg === 'connect' ? <Connect /> : seg === 'system' ? <System /> : seg === 'traces' ? (id ? <TracePage id={id} /> : <Traces />) : seg === 'dashboards' ? (id ? <DashboardPage id={id} /> : <Dashboards />) : <Logs />}
      </main>
    </div></BellHost></ProjectsCtx.Provider></MeCtx.Provider>
  )
}

loadLang().then(() => createRoot(document.getElementById('root')!).render(<StrictMode><Toasts><App /></Toasts></StrictMode>))
