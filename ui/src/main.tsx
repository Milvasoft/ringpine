import { StrictMode, useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { createRoot } from 'react-dom/client'
import './app.css'
import { AccountMenu, Bell, BellHost } from './Account'
import { loadLang, t, useLang, type Key } from './i18n'
import { api, brand, go, ProjectsCtx, scope, setParams, useApi, useLocation, useProjects, useStored, type Project } from './lib'
import { MeCtx, type AuthState } from './me'
import { useGlide } from './motion'
import { Empty, Icon, Link, Logo, Select, Toasts } from './ui'
import { Waiting } from './Waiting'
import { AppPage, Apps } from './pages/Apps'
import { AlertsPage } from './pages/Notify'
import { Authorize } from './pages/Authorize'
import { Connect } from './pages/Connect'
import { DashboardPage, Dashboards } from './pages/Dashboards'
import { Deploys, Fixes, System } from './pages/Small'
import { HostPage } from './pages/Host'
import { Hosts } from './pages/Hosts'
import { Incident } from './pages/Incident'
import { Login, MustChange } from './pages/Login'
import { SecondStep } from './pages/Passkeys'
import { Logs } from './pages/Logs'
import { Metrics } from './pages/Metrics'
import { Monitors } from './pages/Monitors'
import { OperationPage } from './pages/Operation'
import { PatternPage, Patterns } from './pages/Patterns'
import { Profile } from './pages/Profile'
import { Settings, settingsPerms } from './pages/Settings'
import { ServiceMap } from './pages/ServiceMap'
import { ServicePage, Services } from './pages/Services'
import { TracePage } from './pages/Trace'
import { Traces } from './pages/Traces'

// need: biri yeterlidir; boşsa herkese açıktır
const NAV: { to: string; k: Key; need: string[] }[] = [{ to: '/logs', k: 'logs', need: ['logs.read'] }, { to: '/traces', k: 'traces', need: ['logs.read'] }, { to: '/map', k: 'map', need: ['logs.read'] }, { to: '/metrics', k: 'metrics', need: ['logs.read'] }, { to: '/incident', k: 'incident', need: ['logs.read'] }, { to: '/patterns', k: 'patterns', need: ['logs.read'] }, { to: '/services', k: 'services', need: ['logs.read'] }, { to: '/apps', k: 'apps', need: ['logs.read'] }, { to: '/hosts', k: 'hosts', need: ['logs.read'] }, { to: '/dashboards', k: 'dashboards', need: ['logs.read'] }, { to: '/deploys', k: 'deploys', need: ['logs.read'] }, { to: '/fixes', k: 'fixes', need: ['logs.read'] }, { to: '/monitors', k: 'monitors', need: ['logs.read'] }, { to: '/alerts', k: 'alerts', need: ['logs.read'] }, { to: '/connect', k: 'connect', need: [] }, { to: '/system', k: 'system', need: ['system.read'] }, { to: '/settings', k: 'settings', need: settingsPerms }]
// Menü başlıkları; burada adı geçmeyen sayfa son başlığın altına düşer
const GROUPS: { k: Key; of: string[] }[] = [{ k: 'navFind', of: ['logs', 'incident', 'patterns', 'traces', 'fixes'] }, { k: 'navWatch', of: ['services', 'map', 'apps', 'hosts', 'metrics', 'dashboards', 'monitors', 'alerts'] }, { k: 'navManage', of: ['deploys', 'connect', 'system', 'settings'] }]
const grouped = (nav: typeof NAV) => GROUPS.map((g, i) => ({ k: g.k, items: [...g.of.flatMap((k) => nav.filter((n) => n.k === k)), ...(i === GROUPS.length - 1 ? nav.filter((n) => !GROUPS.some((x) => x.of.includes(n.k))) : [])] })).filter((g) => g.items.length)
// Sayfa değişince seçili zaman aralığı ve proje korunur
const keep = () => { const p = new URLSearchParams(location.search), r = new URLSearchParams({ in: '' }); for (const k of ['from', 'to', 'project']) if (p.get(k)) r.set(k, p.get(k)!); return '?' + r }

function ProjectSwitch() {
  const { all, many } = useProjects(), { params } = useLocation(), now = scope()
  if (!many && !now) return null
  // Süzgeçteki servis başka projede olmayabilir
  return <div className="projectpick"><Select label={t('project')} tour="nav-project" width="100%" value={now} onChange={(v) => setParams({ project: v, in: null, service: null, env: null, within: null, cursor: null, ...(params.get('live') ? { live: null } : {}) })} options={[{ value: '', label: t('allProjects') }, ...all.map((p) => ({ value: p.id, label: p.name }))]} /></div>
}

function Side({ open, children }: { open: boolean; children: ReactNode }) { const ref = useGlide<HTMLElement>('.nav[aria-current]'); return <nav ref={ref} className={'side' + (open ? ' open' : '')} aria-label={t('menu')}>{children}</nav> }

function App() {
  useLang()
  const { path } = useLocation()
  const [theme, setTheme] = useStored<'auto' | 'light' | 'dark'>('theme', 'auto')
  const [open, setOpen] = useState(false)
  const auth = useApi<AuthState>('/auth')
  const { reload } = auth
  const projects = useApi<Project[]>(auth.data?.signedIn && !auth.data.user?.mustChange && !auth.data.user?.secondStepMissing ? '/projects' : null), all = projects.data ?? []
  // Bekleme ekranı da doğru renkle açılsın diye ilk boyamadan önce
  useLayoutEffect(() => {
    const m = matchMedia('(prefers-color-scheme: dark)')
    const f = () => {
      const now = theme === 'auto' ? (m.matches ? 'dark' : 'light') : theme
      document.documentElement.dataset.theme = now
      const bg = getComputedStyle(document.documentElement).getPropertyValue('--bg').trim()
      document.querySelectorAll('meta[name=theme-color]').forEach((x) => x.setAttribute('content', bg))
      // Yüklü uygulamanın sistem çubukları rengini buradan alır (vite.config.ts)
      document.querySelector('link[rel=manifest]')?.setAttribute('href', now === 'light' ? '/manifest-light.webmanifest' : '/manifest.webmanifest')
    }
    f(); m.addEventListener('change', f)
    return () => m.removeEventListener('change', f)
  }, [theme])
  useEffect(() => { addEventListener('signed-out', reload); return () => removeEventListener('signed-out', reload) }, [reload])
  useEffect(() => { if (auth.data?.ready !== false && !auth.error) return; const x = setInterval(reload, 2000); return () => clearInterval(x) }, [auth.data?.ready, auth.error, reload])
  const mark = <><Logo /><span translate="no">{brand.name}</span></>
  // Yeniden denerken hata yerinde kalır, ekran yanıp sönmez
  const down = useRef(auth.error), [spoken, setSpoken] = useState(false), error = auth.error ?? (auth.loading ? down.current : undefined)
  useEffect(() => { down.current = error })
  useEffect(() => { void loadLang().then(() => setSpoken(true)) }, [])
  if (!spoken || (!auth.data && !error)) return <Waiting now full />
  if (!error && !auth.data!.ready) return <Waiting now full text={t('starting')} />
  if (error || !auth.data!.signedIn) return <Login state={auth.data} error={error} onDone={reload} />
  const me = auth.data!.user!, out = () => api('/auth/logout', { method: 'POST' }).then(reload)
  if (me.mustChange) return <MustChange min={auth.data!.minPassword} onDone={reload} onSignOut={out} />
  if (me.secondStepMissing) return <SecondStep onDone={reload} onSignOut={out} />
  if (path === '/oauth/authorize') return <Authorize user={me} onSignOut={out} />
  const nav = NAV.filter((n) => !n.need.length || n.need.some((p) => me.permissions.includes(p))), logs = me.permissions.includes('logs.read')
  if (path === '/') { queueMicrotask(() => go(nav[0].to, true)); return null }
  const seg = path.split('/')[1], id = decodeURIComponent(path.split('/')[2] ?? '')
  const known = NAV.find((n) => n.to === '/' + seg), allowed = !known || nav.includes(known)
  return (
    <MeCtx.Provider value={{ me, sso: auth.data!.sso, minPassword: auth.data!.minPassword, reload }}><ProjectsCtx.Provider value={{ all, many: all.length > 1, reload: projects.reload }}><BellHost on={logs}><div className="app">
      <a className="skip" href="#main" onClick={(e) => { e.preventDefault(); document.getElementById('main')?.focus() }}>{t('skipToContent')}</a>
      <div className="topbar"><button className="btn ghost icon menu-btn" aria-label={t('menu')} aria-expanded={open} onClick={() => setOpen(!open)}><Icon n="menu" /></button><div className="brand grow">{mark}</div><Bell className="btn ghost icon" /></div>
      {open && <div className="veil only-s" onClick={() => setOpen(false)} />}
      <Side open={open}>
        <div className="brand">{mark}</div>
        <ProjectSwitch />
        {grouped(nav).map((g) => <div key={g.k} className="navgroup" role="group" aria-labelledby={'ng-' + g.k}><h2 id={'ng-' + g.k}>{t(g.k)}</h2>{g.items.map((n) => <Link key={n.k} to={n.to + keep()} className="nav" data-tour={`nav-${n.k}`} aria-current={'/' + seg === n.to ? 'page' : undefined} onClick={() => setOpen(false)}><Icon n={n.k} />{t(n.k)}</Link>)}</div>)}
        <div className="grow" />
        <div className="sidefoot">
          <Bell className="nav quiet" />
          <AccountMenu theme={theme} setTheme={setTheme} onSignOut={out} />
        </div>
      </Side>
      <main key={seg === 'settings' ? seg : seg + id} id="main" tabIndex={-1}>
        {!allowed ? <div className="page"><div className="card"><Empty title={t('err.forbidden')} text={t('forbiddenText')} /></div></div> : seg === 'alerts' ? <AlertsPage /> : seg === 'settings' ? <Settings id={id} /> : seg === 'profile' ? <Profile /> : seg === 'incident' ? <Incident /> : seg === 'patterns' ? (id ? <PatternPage id={id} /> : <Patterns />) : seg === 'services' ? (id ? <ServicePage name={id} /> : <Services />) : seg === 'apps' ? (id ? <AppPage name={id} /> : <Apps />) : seg === 'hosts' ? (id ? <HostPage name={id} /> : <Hosts />) : seg === 'deploys' ? <Deploys /> : seg === 'fixes' ? <Fixes /> : seg === 'connect' ? <Connect /> : seg === 'system' ? <System /> : seg === 'traces' ? (id ? <TracePage id={id} /> : <Traces />) : seg === 'map' ? <ServiceMap /> : seg === 'metrics' ? <Metrics /> : seg === 'monitors' ? <Monitors /> : seg === 'operation' ? <OperationPage /> : seg === 'dashboards' ? (id ? <DashboardPage id={id} /> : <Dashboards />) : <Logs />}
      </main>
    </div></BellHost></ProjectsCtx.Provider></MeCtx.Provider>
  )
}

createRoot(document.getElementById('root')!).render(<StrictMode><Toasts><App /></Toasts></StrictMode>)
