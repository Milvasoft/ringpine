// The one place for the public address. Canonical links, hreflang, sitemap and the social image use it.
export const SITE_URL = (globalThis.process?.env?.SITE_URL ?? 'https://ringpine.example').replace(/\/$/, '')
export const REPO = 'https://github.com/Milvasoft/ringpine'
export const LANGS = [
  { code: 'en', path: '/', name: 'English', og: 'en_US' },
  { code: 'tr', path: '/tr/', name: 'Türkçe', og: 'tr_TR' },
  { code: 'zh', path: '/zh/', name: '中文', og: 'zh_CN', hreflang: 'zh-Hans' },
  { code: 'fr', path: '/fr/', name: 'Français', og: 'fr_FR' },
]
