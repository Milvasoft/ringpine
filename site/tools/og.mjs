// Draws public/og.png (1200 x 630) from the site's own scene. Needs a local Chrome or Edge; run it after a change of the opening text.
//   node build.mjs --preview 4331   (in another terminal)
//   node tools/og.mjs [http://127.0.0.1:4331] [path to chrome]
import { spawn } from 'node:child_process'
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
const [base = 'http://127.0.0.1:4331', chrome = process.platform === 'win32' ? 'C:/Program Files/Google/Chrome/Application/chrome.exe' : process.platform === 'darwin' ? '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome' : 'google-chrome'] = process.argv.slice(2)
const profile = mkdtempSync(join(tmpdir(), 'og-')), port = 9473, sleep = (n) => new Promise((r) => setTimeout(r, n))
const child = spawn(chrome, ['--headless=new', `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`, '--no-first-run', '--hide-scrollbars', '--window-size=1200,630', base], { stdio: 'ignore' })
let page; for (let i = 0; i < 50 && !page; i++) { await sleep(200); page = await fetch(`http://127.0.0.1:${port}/json`).then((r) => r.json()).then((l) => l.find((x) => x.type === 'page')).catch(() => null) }
const ws = new WebSocket(page.webSocketDebuggerUrl), wait = new Map(); let id = 0; await new Promise((r) => (ws.onopen = r))
ws.onmessage = (e) => { const m = JSON.parse(e.data); wait.get(m.id)?.(m.result) }
const send = (method, params = {}) => new Promise((r) => { wait.set(++id, r); ws.send(JSON.stringify({ id, method, params })) })
await send('Emulation.setDeviceMetricsOverride', { width: 1200, height: 630, deviceScaleFactor: 1, mobile: false })
await send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] }); await sleep(800)
await send('Runtime.evaluate', { expression: `(() => { const c = document.querySelector('[data-cap="2"]'); c.querySelector('h2').textContent = document.querySelector('h1').textContent; c.querySelector('h2').style.fontSize = '58px'; c.querySelector('p').remove(); document.head.insertAdjacentHTML('beforeend', '<style>.ctl,.top nav,.tools{display:none!important}.brand{font-size:26px!important}.brand img{width:44px;height:44px}.top{height:96px!important;background:none!important}</style>'); const s = document.querySelector('#top'); scrollTo({ top: 0.62 * (s.offsetHeight - innerHeight), behavior: 'instant' }) })()` })
await sleep(2500)
writeFileSync(new URL('../public/og.png', import.meta.url), Buffer.from((await send('Page.captureScreenshot', { format: 'png' })).data, 'base64'))
child.on('exit', () => setTimeout(() => { try { rmSync(profile, { recursive: true, force: true }) } catch {} process.exit(0) }, 500))
send('Browser.close')
