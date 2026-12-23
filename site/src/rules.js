// The server's own rules, ported for the "paste a line" example: src/Server/Ingest/Masker.cs (the common cases) and PatternExtractor.Normalize.
const word = (c) => /[\p{L}\p{Nd}_/\\]/u.test(c), inner = (c) => '-.:@+%#,'.includes(c), digit = /[0-9]/
const luhn = (d) => { let s = 0; for (let i = 0; i < d.length; i++) { let n = +d[d.length - 1 - i]; if (i % 2 && (n *= 2) > 9) n -= 9; s += n } return s % 10 === 0 }
const isCard = (v) => { const d = v.replace(/\D/g, ''); return ((d[0] === '4' && [13, 16, 19].includes(d.length)) || (/^(5[1-5]|2[2-7]|35|9792)/.test(d) && d.length === 16) || (/^3[47]/.test(d) && d.length === 15) || (/^(6011|62|64|65)/.test(d) && d.length >= 16)) && luhn(d) }
/** FNV-1a stands in for the server's keyed hash: same value, same alias. */
const alias = (kind, v) => { if (v[0] === '<') return v; let h = 0x811c9dc5; for (const c of v) h = Math.imul(h ^ c.charCodeAt(0), 0x01000193); return `<${kind}:${(h >>> 0).toString(16).padStart(8, '0')}>` }
const harmless = /^(?:[<{*].*|null|undefined|required|invalid|missing|expired|not|true|false)$/i

export function mask(s) {
  return s
    .replace(/\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]*)?/g, (m) => alias('jwt', m))
    .replace(/\b(?:AKIA|ASIA)[A-Z0-9]{16}\b|\b(?:ghp|gho|ghs|ghu)_[A-Za-z0-9]{20,}|\bsk[-_][A-Za-z0-9_-]{16,}/g, (m) => alias('key', m))
    .replace(/(\b(?:bearer|basic)\s+)([A-Za-z0-9._~+/=-]{8,})/gi, (_, a, b) => a + alias('secret', b))
    .replace(/(:\/\/[^/\s:@]*:)([^/\s@]+)(@)/g, (_, a, b, c) => a + alias('secret', b) + c)
    .replace(/((?:password|passwd|pwd|secret|access_?token|refresh_?token|api[_-]?key|token)["']?\s*(?:=|:|\bis\b)\s*["']?)([^\s"',;&}\])<]{3,})/gi, (m, a, b) => (harmless.test(b) ? m : a + alias('secret', b)))
    .replace(/[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63})*\.[A-Za-z]{2,24}\b/g, (m) => alias('email', m.toLowerCase()))
    .replace(/\d(?:[ -]?\d){12,18}(?![\w-])/g, (m) => (isCard(m) ? alias('card', m) : m))
}

export function pattern(message) {
  const s = message.split(/[\r\n]/)[0].slice(0, 2000); let out = '', i = 0
  const star = () => { if (/<\*>[ ,]$/.test(out)) out = out.slice(0, -1); else if (/<\*>, $/.test(out)) out = out.slice(0, -2); else if (!out.endsWith('<*>')) out += '<*>' }
  while (i < s.length && out.length < 400) {
    const c = s[i]
    if (`"'\``.includes(c)) { const end = s.indexOf(c, i + 1); if ((i === 0 || !/[\p{L}\p{Nd}]/u.test(s[i - 1])) && end > 0 && end - i <= 300) { out += c; star(); out += c; i = end + 1; continue } out += c; i++; continue }
    if (c === '<') { const end = s.indexOf('>', i); if (end > i && end - i < 40 && s.slice(i, end).includes(':')) { star(); i = end + 1; continue } }
    if (!word(c)) { out += c; i++; continue }
    let j = i; while (j < s.length && (word(s[j]) || (inner(s[j]) && j + 1 < s.length && word(s[j + 1])))) j++
    const w = s.slice(i, j)
    if (digit.test(w) && !/[/\\@]/.test(w)) star()
    else if (digit.test(w)) out += w.split(/([/\\])/).map((x) => (digit.test(x) && !/^v\d\d?$/.test(x) ? '<*>' : x)).join('')
    else if (/^[0-9a-f-]{32,}$/i.test(w)) star()
    else out += w
    i = j
  }
  return out.trimEnd()
}
