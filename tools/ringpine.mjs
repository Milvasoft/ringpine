#!/usr/bin/env node
// Sunucuyla komut satırından konuşur. Bağımlılığı yoktur; Node 20 ve üstünde tek dosya olarak çalışır.
import { readFileSync, writeFileSync, createWriteStream } from 'node:fs'
import { Readable } from 'node:stream'
import { pipeline } from 'node:stream/promises'
import { parseArgs } from 'node:util'
import { pathToFileURL } from 'node:url'

const HELP = `Usage: node ringpine.mjs <command> [query] [options]

  search [query]     Find log lines. --from --to --limit (default 100) --json
  tail [query]       Follow new lines until you press Ctrl+C. --json
  incident           Summary of what went wrong. --service --env --version --from --to --json
  deploy             Record a deploy. --service --version [--env --commit --previous-version --previous-commit --url --message]
  export [query]     Download lines. --format ndjson|csv --limit --from --to --out <file>
  settings export    Write the settings file. --out <file> --kinds rules,dashboards
  settings diff      Show what a settings file would change. --file <file> [--remove]
  settings import    Apply a settings file. --file <file> [--remove]

Common options: --project <id>, --help
Times: 15m, 1h, 7d (ago) or 2026-01-31T10:00:00Z. The default window is the last hour.

Environment:
  RINGPINE_URL            address of the server, for example https://logs.example.com
  RINGPINE_KEY            API key with the scope "read"; a sending key is enough for deploy
  RINGPINE_SETTINGS_KEY   settings key for the settings commands
  RINGPINE_SECRET_<NAME>  value of a placeholder: \${channel.ops.secret} is read from RINGPINE_SECRET_CHANNEL_OPS_SECRET

Exit codes: 0 done, 1 failed, 2 wrong usage, 3 settings diff found changes`

export const OPTIONS = Object.fromEntries([...['from', 'to', 'limit', 'service', 'env', 'version', 'commit', 'previous-version', 'previous-commit', 'url', 'message', 'format', 'out', 'file', 'kinds', 'project', 'max-tokens'].map((k) => [k, { type: 'string' }]), ...['json', 'remove', 'help'].map((k) => [k, { type: 'boolean' }])])
class Usage extends Error { }

// Log satırındaki denetim karakterleri uçbirimi yönetemesin
export const plain = (s) => String(s ?? '').replace(/[\u0000-\u0008\u000b-\u001f\u007f-\u009f\u202a-\u202e\u2066-\u2069]/g, (c) => c === '\r' ? '' : '\ufffd')
export const line = (r) => plain(`${r.ts}  ${String(r.level).toUpperCase().padEnd(5)}  ${r.service}${r.env ? '/' + r.env : ''}  ${r.message}`) + (r.exception ? '\n' + plain(r.exception).split('\n').map((l) => '    ' + l).join('\n') : '')
export const variable = (name) => 'RINGPINE_SECRET_' + name.replace(/[^A-Za-z0-9]+/g, '_').toUpperCase()
export function secrets(text, env) {
  const all = {}
  for (const [, name] of text.matchAll(/\$\{([A-Za-z0-9._-]{1,120})\}/g)) if (env[variable(name)]) all[name] = env[variable(name)]
  return all
}
export function address(v) {
  let u
  try { u = new URL(v) } catch { throw new Usage('Set RINGPINE_URL to the address of the server.') }
  if (!['http:', 'https:'].includes(u.protocol)) throw new Usage('RINGPINE_URL must start with http:// or https://.')
  return u.href.replace(/\/+$/, '')
}
/** Bölünmüş gelen akıştan tam satırları verir. */
export async function* lines(chunks) {
  const d = new TextDecoder()
  let rest = ''
  for await (const c of chunks) { rest += d.decode(c, { stream: true }); const all = rest.split('\n'); rest = all.pop(); yield* all }
  if (rest) yield rest
}

export async function main(argv, env = process.env, out = (s) => process.stdout.write(s + '\n'), err = (s) => process.stderr.write(s + '\n')) {
  let o, args
  try { ({ values: o, positionals: args } = parseArgs({ args: argv, options: OPTIONS, allowPositionals: true })) } catch (e) { throw new Usage(e.message) }
  let [cmd, ...rest] = args
  if (o.help || !cmd) { out(HELP); return cmd || o.help ? 0 : 2 }
  if (cmd === 'settings') cmd += ' ' + (rest.shift() ?? '')
  const base = address(env.RINGPINE_URL ?? '')
  const name = cmd.startsWith('settings ') ? 'RINGPINE_SETTINGS_KEY' : 'RINGPINE_KEY', key = env[name]
  if (!key) throw new Usage(`Set ${name}.`)
  const need = (...names) => { for (const n of names) if (!o[n]) throw new Usage(`--${n} is required.`) }
  const query = rest.join(' ')

  async function call(path, params, body) {
    const u = new URL(base + path)
    for (const [k, v] of Object.entries({ ...params, project: o.project })) if (v !== undefined && v !== '') u.searchParams.set(k, v)
    let r
    // Anahtar başka bir adrese yönlendirilmesin
    try { r = await fetch(u, { method: body ? 'POST' : 'GET', redirect: 'error', headers: { authorization: `Bearer ${key}`, ...(body && { 'content-type': 'application/json' }) }, body: body && JSON.stringify(body) }) } catch (e) { throw new Error(`Cannot reach ${base}: ${e.cause?.message ?? e.message}`) }
    if (r.ok) return r
    const text = await r.text()
    let e
    try { e = JSON.parse(text) } catch { }
    if (e?.plan) return { plan: e.plan, error: e.error }
    throw new Error(`${r.status} ${e?.error ?? text.slice(0, 300)}${e?.permission ? ` (needs ${e.permission})` : ''}${e?.position >= 0 ? ` at character ${e.position + 1}` : ''}`)
  }

  switch (cmd) {
    case 'search': {
      let left = Number(o.limit ?? 100), cursor
      if (!Number.isInteger(left) || left < 1) throw new Usage('--limit must be a whole number above 0.')
      while (left > 0) {
        const r = await (await call('/api/search', { query, from: o.from, to: o.to, limit: Math.min(left, 500), cursor })).json()
        for (const x of r.rows) out(o.json ? JSON.stringify(x) : line(x))
        left -= r.rows.length; cursor = r.cursor
        if (r.partial) err('Only part of the time range was searched. Choose a shorter one.')
        if (!cursor || !r.rows.length) break
      }
      return 0
    }
    case 'tail': {
      const r = await call('/api/tail', { query })
      for await (const l of lines(r.body)) {
        if (!l.startsWith('data: ')) continue
        const d = JSON.parse(l.slice(6))
        for (const x of d.rows) out(o.json ? JSON.stringify(x) : line(x))
        if (d.skipped) err(`${d.skipped} more lines were not shown.`)
      }
      throw new Error('The server closed the connection.')
    }
    case 'incident': {
      const r = await (await call('/api/incident', { from: o.from ?? '1h', to: o.to, service: o.service, env: o.env, version: o.version, maxTokens: o['max-tokens'] })).json()
      out(o.json ? JSON.stringify(r.data) : plain(r.text))
      return 0
    }
    case 'deploy': {
      need('service', 'version')
      const d = await (await call('/api/deploys', {}, { service: o.service, version: o.version, env: o.env, commit: o.commit, previousVersion: o['previous-version'], previousCommit: o['previous-commit'], url: o.url, message: o.message, project: o.project })).json()
      out(o.json ? JSON.stringify(d) : `Recorded ${plain(o.service)} ${plain(o.version)}.`)
      return 0
    }
    case 'export': {
      const r = await call('/api/export', { query, format: o.format ?? 'ndjson', from: o.from, to: o.to, limit: o.limit })
      if (o.out) { await pipeline(Readable.fromWeb(r.body), createWriteStream(o.out)); err(`Written to ${o.out}.`) } else for await (const c of r.body) if (!process.stdout.write(c)) await new Promise((f) => process.stdout.once('drain', f))
      return 0
    }
    case 'settings export': {
      const text = await (await call('/api/settings/file', { kinds: o.kinds })).text()
      if (o.out) { writeFileSync(o.out, text); err(`Written to ${o.out}.`) } else out(text.trimEnd())
      return 0
    }
    case 'settings diff':
    case 'settings import': {
      need('file')
      const text = readFileSync(o.file, 'utf8')
      let file
      try { file = JSON.parse(text) } catch (e) { throw new Error(`${o.file} is not valid JSON: ${e.message}`) }
      const r = await call('/api/settings/file', {}, { file, secrets: secrets(text, env), remove: !!o.remove, apply: cmd === 'settings import' })
      const plan = r.plan ?? await r.json()
      if (o.json) out(JSON.stringify(plan, null, 2))
      else {
        for (const c of plan.changes) out(plain(`${c.error ? '!' : { add: '+', change: '~', remove: '-', extra: '?' }[c.action] ?? ' '} ${c.kind} ${c.id}${c.name && c.name !== c.id ? ` (${c.name})` : ''}${c.error ? `: ${c.error}` : c.fields.length ? `: ${c.fields.map((f) => f.name).join(', ')}` : c.action === 'extra' ? ': not in the file, kept' : ''}`))
        for (const p of plan.placeholders) if (p.state === 'missing') out(plain(`! ${p.kind} ${p.item}: set ${variable(p.name)}`))
        out(`${plan.added} added, ${plan.changed} changed, ${plan.removed} removed, ${plan.same} unchanged, ${plan.errors} errors${plan.applied ? '. Applied.' : '. Nothing was written.'}`)
      }
      if (plan.errors || r.error) return 1
      return cmd === 'settings diff' && plan.added + plan.changed + plan.removed > 0 ? 3 : 0
    }
    default: throw new Usage(`Unknown command: ${plain(cmd)}`)
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  process.stdout.on('error', (e) => process.exit(e.code === 'EPIPE' ? 0 : 1)) // "| head" gibi erken kapanan alıcı
  main(process.argv.slice(2)).then((c) => { process.exitCode = c }, (e) => { process.stderr.write(plain(e.message) + (e instanceof Usage ? '\nRun with --help for the list of commands.' : '') + '\n'); process.exitCode = e instanceof Usage ? 2 : 1 })
}
