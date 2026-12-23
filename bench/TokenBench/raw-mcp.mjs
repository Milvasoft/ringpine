// Karşılaştırma kolu: alışılmış bir log MCP'si gibi, yalnızca ham satır arar ve JSON döner.
import { createInterface } from 'node:readline'
const { LOGS_URL: url, LOGS_KEY: key } = process.env, api = async (p) => { const r = await fetch(url + '/api' + p, { headers: { 'x-api-key': key } }); if (!r.ok) throw new Error(await r.text()); return r.json() }
const tools = [
  { name: 'list_services', description: 'List the services that sent logs, with their environments.', inputSchema: { type: 'object', properties: {} } },
  { name: 'search_logs', description: 'Search raw log records. Returns matching records, newest first, and the total number of matches.', inputSchema: { type: 'object', properties: { text: { type: 'string', description: 'Text that the message or the exception must contain' }, service: { type: 'string' }, min_level: { type: 'string', enum: ['debug', 'info', 'warn', 'error'] }, from: { type: 'string', description: 'ISO time, or a relative value such as 1h. Default 1h' }, to: { type: 'string', description: 'ISO time. Default now' }, limit: { type: 'integer', description: 'Default 50, at most 200' } } } },
]
async function call(name, a) {
  if (name === 'list_services') return JSON.stringify((await api('/services?from=24h')).map((s) => ({ service: s.service, env: s.env })))
  const q = [a.text && `"${String(a.text).replace(/(["\\])/g, '\\$1')}"`, a.service && `service = "${a.service}"`, a.min_level && `level >= ${a.min_level}`].filter(Boolean).join(' and ')
  const p = new URLSearchParams({ query: q, from: a.from ?? '1h', ...(a.to ? { to: a.to } : {}) })
  const [s, h] = await Promise.all([api(`/search?${p}&limit=${Math.min(200, Math.max(1, a.limit ?? 50))}`), api(`/histogram?${p}&buckets=10`)])
  return JSON.stringify({ total: h.rows.reduce((n, r) => n + Number(r.n), 0), records: s.rows.map((r) => ({ timestamp: r.ts, level: r.level, service: r.service, env: r.env, host: r.host, version: r.version, message: r.message, ...(r.exception ? { exception: r.exception } : {}), ...(r.trace_id ? { trace_id: r.trace_id } : {}), attributes: r.attrs })) })
}
createInterface({ input: process.stdin }).on('line', async (line) => {
  const m = JSON.parse(line); if (m.id === undefined) return
  let result
  if (m.method === 'initialize') result = { protocolVersion: m.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'raw-logs', version: '1' } }
  else if (m.method === 'tools/list') result = { tools }
  else if (m.method === 'tools/call') try { result = { content: [{ type: 'text', text: await call(m.params.name, m.params.arguments ?? {}) }] } } catch (e) { result = { isError: true, content: [{ type: 'text', text: e.message }] } }
  else result = {}
  process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: m.id, result }) + '\n')
})
