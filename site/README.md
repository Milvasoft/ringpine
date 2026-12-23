# Ringpine website

The static marketing site: one page in four languages (`/`, `/tr/`, `/zh/`, `/fr/`), built without a framework. The only dependency is esbuild. The finished pages load nothing from other servers and set no cookies.

## Commands

Node 20 or newer.

```bash
npm ci
npm run dev       # http://localhost:4330, reloads on a change
npm run build     # writes dist/
npm run preview   # builds, then serves dist/ on http://localhost:4331
```

`dist/` can be served by any static file server. Files under `/a/` have a hash in their name and can be cached for a year. Serve `404.html` for unknown addresses.

## Public address

Canonical links, `hreflang`, the sitemap and the social image need the real address. Until it is known, `src/config.js` holds a placeholder. Set it for a build with:

```bash
SITE_URL=https://example.com npm run build
```

## Where things are

| File | Content |
| --- | --- |
| `src/facts.js` | Every number, command, code sample and feature id. Change facts here. Measurements come from `docs/measurements.md` and `bench/`. |
| `src/i18n/*.js` | The texts. The build stops when a language misses a text that `en.js` has. |
| `src/page.js` | The page template and its sections |
| `src/scene.js` | The opening scene (canvas) |
| `src/demo.js` | Sample log lines of the demo shop |
| `src/rules.js` | The server's masking and grouping rules, ported for "Paste a line". Keep it equal to `Masker` and `PatternExtractor`. |
| `src/packet.js` | A packet recorded by the token benchmark, unchanged |
| `src/app.js` | Everything interactive outside the scene |
| `klavoz.map.json` | Names of the controls that a guided tour can point at |

### Adding a feature

1. Add its id to the right list in `src/facts.js`, for example `MORE`.
2. Add its text under the same id in all four files in `src/i18n/`.
3. When the version changes, update `VERSION` in `src/facts.js`.
4. The section "What comes next" shows parts that are in no release yet (`NEXT` in `src/facts.js`, `next` in the language files). When they are released, move their texts to the sections above and remove `${next()}` from `src/page.js`.

## Social image

`public/og.png` is a picture of the scene. Draw it again after changing the opening text or the scene. It needs Chrome:

```bash
npm run preview          # in one terminal
node tools/og.mjs        # in another
```

## Fonts

Mona Sans and Cascadia Mono, both under the SIL Open Font License 1.1 (`src/fonts/OFL-*.txt`). They are cut down to Latin; the letters that only Turkish and French need are in small extra files that load when used. Chinese uses the fonts of the reader's system.
