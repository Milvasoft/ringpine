/**
 * Girişin arkasındaki orman: her çam log satırlarından örülüdür, her satır gövdenin çevresinde bir yaydır. Yandan bakınca
 * çam, tepeden bakınca logodaki gibi yaş halkaları görünür; girişte kamera tepeye çıkar ve halkaların içinden panele iner.
 *
 * Kitaplıksız, tek tuvalde WebGL 2. Yoksa sayfa yalnızca zeminiyle kalır. Kareler yetişmezse çizim kendini hafifletir.
 */
export interface Forest {
  /** Her tuşta kökten yayılan dalga. */ pulse(power?: number): void
  /** Hatalı giriş: ağaç silkelenir, bir sıra satır kırmızıya döner. */ fail(on: boolean): void
  /** Hareketi durdurur; resim ve tek karelik tepkiler kalır. */ hold(on: boolean): void
  /** Sunucu yanıtı beklenirken halkalar döner. */ wait(on: boolean): void
  /** Tepeye çıkar, halkaların içinden iner. Ekranda yalnızca zemin kaldığında biter. */ enter(): Promise<void>
  theme(dark: boolean): void
  stop(): void
}

const TAU = Math.PI * 2, LAYERS = 64, TOP = 7.4
// Hafif düzeylerde uzak ağaç, yayın köşesi ve piksel azalır; sonuncusu tek karelik resimdir
const LEVELS = [{ trees: 74, steps: 14, pixels: 1.75 }, { trees: 74, steps: 10, pixels: 1.25 }, { trees: 40, steps: 8, pixels: 1 }, { trees: 22, steps: 6, pixels: .75 }], STILL = LEVELS.length
const KEY = 'login-forest'

const VERTEX = `#version 300 es
precision highp float;
layout(location=0) in vec3 p; layout(location=1) in vec2 n; layout(location=2) in vec4 a; layout(location=3) in vec4 b; layout(location=4) in vec3 c;
uniform mat4 vp; uniform float t,spin,intro,open,hollow,bad,shake,ratio; uniform vec3 mouse; uniform vec2 wave[8]; uniform int waves;
out vec3 vn; out vec3 at; out float lit; out float red; out float kind; out float tone; out float self;
void main(){
  // a: yer x, yer z, yükseklik, yarıçap   b: başlangıç, dilim, doluluk, tohum   c: ölçek, tür (0 dal, 1 amber, 2 gövde, 3 gelen satır, 4 kök halkası), yükseklik oranı
  float seed=b.w, k=c.y, R=a.w, y=a.z, hero=step(length(a.xy),.01), fill=b.z, start=b.x;
  float way=mod(floor(y*6.3/c.x+.5),2.)*2.-1.;
  start+=k>.5&&k<1.5&&hero>.5?sin(t*.21)*.3:spin*way*(.35+seed*.65)*(k>3.5?.25:1.);
  float born=length(a.xy)*.028+c.z*.5+seed*.14;
  float g=clamp((intro*1.9-born)*2.6,0.,1.); g=1.-pow(1.-g,3.);
  float gone=0.;
  if(k>2.5&&k<3.5){ // gelen satır: dışarıdan sarılarak ağaca iner ve yerine oturur
    float f=fract(t*(.045+seed*.035)+seed*7.3), s=f*f*(3.-2.*f);
    R=mix(a.w+3.2+seed*3.4,a.w+.04,s); y=mix(a.z+1.1+seed,a.z,s); start+=s*(2.4+seed*2.);
    gone=1.-smoothstep(0.,.25,f)*(1.-smoothstep(.93,1.,f)); g*=1.-open;
  }
  fill=mix(fill,1.02,open*hero*step(k,2.5));
  float ang=start+b.y*fill*(.5+(p.x-.5)*g);
  float d=length(vec3(a.x,y*1.15,a.y)); float w=0.;
  for(int i=0;i<waves;i++){ float q=d-wave[i].x*9.5; w+=exp(-q*q*1.5)*wave[i].y; }
  R*=1.+w*.13+.02*sin(t*.9+y*1.7+a.x);
  // Önce aralıklar kapanıp halkalar belirir, sonra orta açılır
  if(k<1.5) R+=hero*(open*.42+hollow*(1.5+1.3*c.z)); if(k>1.5&&k<2.5) y-=60.*open*hero;
  vec4 mid=vp*vec4(a.x,y,a.y,1.); vec2 near=(mid.xy/mid.w-mouse.xy)*vec2(ratio,1.);
  float m=exp(-dot(near,near)*9.)*mouse.z; R*=1.+m*.16;
  float thick=c.x*(k>3.5?.012:k>2.5?.02:mix(.031,.03,hero)), deep=c.x*(k>3.5?.022:k>2.5?.03:.075); if(k>.5&&k<1.5){ thick*=1.5; deep*=1.5; R+=.1*hero; }
  thick*=step(.001,g)*(1.-gone); deep*=1.-gone;
  vec2 rad=vec2(cos(ang),sin(ang)); float r=max(.02,R+p.y*deep);
  float bend=y*y*.0034; // rüzgâr
  vec3 at3=vec3(a.x+rad.x*r+bend*sin(t*.55+a.x*.35+a.y*.2),y+p.z*thick-.035*R*(1.-step(1.5,k)),a.y+rad.y*r+bend*.5*sin(t*.43+a.x*.3));
  at3.x+=hero*shake*sin(t*46.+y*1.3)*.12*y/7.;
  vn=vec3(rad.x*n.x,n.y,rad.y*n.x); at=at3;
  float spark=pow(max(0.,sin(t*(.3+seed*.5)+seed*900.)),40.);
  lit=w*.55+m*.75+spark*.8+(k>2.5&&k<3.5?.7:0.);
  red=bad*hero*(1.-smoothstep(.55,.75,abs(y-3.1)))*step(k,2.5); kind=k; tone=seed; self=hero;
  gl_Position=vp*vec4(at3,1.);
}`

const FRAGMENT = `#version 300 es
precision highp float;
in vec3 vn,at; in float lit,red,kind,tone,self; uniform vec3 eye,ground,deep,leaf,tip,amber,alarm; uniform vec4 veil; uniform float clear,far,light; out vec4 o;
void main(){
  vec3 N=normalize(vn);
  float l=.5+.3*max(0.,N.y)+.42*max(0.,dot(N,normalize(vec3(-.55,.5,.67))));
  vec3 col=mix(deep,leaf,pow(tone,1.5)*.85+.06+.14*smoothstep(2.5,7.5,at.y));
  if(kind>.5&&kind<1.5) col=amber;
  if(kind>1.5&&kind<2.5) col=mix(deep,leaf,.18);
  if(kind>3.5) col=mix(ground,leaf,.3);
  col*=mix(l,1.,light*.45)*(1.+.16*self*(1.-light));
  if(kind>.5&&kind<1.5) col=amber*(.94+.14*max(0.,N.y));
  else col=mix(col,tip,clamp(lit,0.,1.)*.8);
  col=mix(col,alarm,red);
  float away=length(at-eye);
  float fog=1.-exp(-pow(max(0.,away-far)*.082,1.15));
  fog=max(fog,(1.-smoothstep(-.3,1.7,at.y))*mix(.35,.9,smoothstep(0.,14.,away-far))*(1.-clear)*(kind>3.5?.35:1.));
  fog=max(fog,(1.-self)*clear*.93);
  // Yazıların altı boş kalır: geniş ekranda sol yan, dar ekranda alt yarı
  float v=veil.w>.5?smoothstep(veil.x,veil.y,gl_FragCoord.y):smoothstep(veil.x,veil.y,gl_FragCoord.x);
  fog=max(fog,(1.-v)*(1.-clear));
  o=vec4(mix(col,ground,clamp(fog,0.,1.)),1.);
}`

const unit = (a: number[]) => { const l = Math.hypot(...a) || 1; return a.map((x) => x / l) }
const cross = (a: number[], b: number[]) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
const dot = (a: number[], b: number[]) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
const clamp = (x: number) => Math.min(1, Math.max(0, x)), soft = (x: number) => x * x * x * (x * (x * 6 - 15) + 10)
const rgb = (hex: string) => [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255)
// Her açılışta aynı orman
const dice = (s: number) => () => { s = (s + 0x6d2b79f5) | 0; let t = Math.imul(s ^ (s >>> 15), 1 | s); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0) / 4294967296 }

const COLORS = {
  dark: { ground: '#0c0f0e', deep: '#12402f', leaf: '#3fc495', tip: '#9ff0cd', amber: '#f2a33a', alarm: '#f0605a' },
  light: { ground: '#f1f4f2', deep: '#0b4a35', leaf: '#2f9d76', tip: '#0fb47c', amber: '#e8901c', alarm: '#d23f3b' },
}

/** Ağacın satırları. Basamaklı yarıçap çam katlarını verir; her katta satırlar farklı uzunlukta, aralıklıdır. */
function plant(out: number[], x: number, z: number, s: number, layers: number, seed: number, hero: boolean) {
  const r = dice(seed), turn = r() * TAU
  for (let i = 0; i < layers; i++) {
    const h = i / (layers - 1), tiers = 5, f = (h * tiers) % 1, R = (.1 + 2.75 * (1 - h) ** .92 * (.5 + .5 * (1 - f))) * s, y = (1.05 + h * (TOP - 1.05)) * s
    const n = Math.max(hero ? 3 : 2, Math.round((R / s) * 2.1 + r() * 1.5)), at = turn + i * 2.4
    for (let j = 0; j < n; j++) {
      const marked = !hero && r() < .003
      out.push(x, z, y, R * (1 - r() * .07), at + (j / n) * TAU, TAU / n, marked ? .9 : .42 + r() * .5, r(), s, marked ? 1 : 0, h)
    }
  }
  for (let i = 0; i < 6; i++) for (let j = 0; j < 3; j++) out.push(x, z, (i * .19 + .02) * s, .2 * s, i + (j / 3) * TAU, TAU / 3, 1, r(), s, 2, 0)
  // Logodaki turuncu parça: aranan tek satır, hep öne bakar
  if (hero) for (let j = 0; j < 2; j++) out.push(x, z, 3.05, 1.92, Math.PI / 2 - .75 + j * .5, .5, 1, .5, s, 1, .32)
}

function grow(trees: number) {
  const out: number[] = [], r = dice(7)
  plant(out, 0, 0, 1, LAYERS, 11, true)
  for (let i = 0; i < 5; i++) for (let j = 0; j < 3; j++) out.push(0, 0, .02, 3.5 + i * .62 + r() * .1, r() * TAU, TAU / 3, .45 + r() * .45, r(), 1, 4, .1 + i * .1)
  for (let i = 0; i < 30; i++) { const h = r() * .85; out.push(0, 0, 1.1 + h * 6.2, .12 + 2.5 * (1 - h), r() * TAU, .22 + r() * .4, 1, r(), 1, 3, h) }
  const put: number[][] = [[0, 0]]
  for (let i = 0, tries = 0; i < trees && tries < 4000; tries++) {
    const z = 3.5 - r() ** .8 * 46, x = (r() * 2 - 1) * (13 + Math.abs(z) * .75)
    // Öne ve kahraman ağacın önüne ağaç dikilmez
    if (put.some(([a, b]) => Math.hypot(a - x, b - z) < 4.3) || (z > -2 && Math.abs(x) < 7.5)) continue
    put.push([x, z]); i++
    plant(out, x, z, .62 + r() * .75, z < -24 ? 17 : z < -9 ? 26 : 42, i + 40, false)
  }
  return new Float32Array(out)
}

function arc(steps: number) {
  const v: number[] = [], e: number[] = []
  for (const [nx, ny, a, b] of [[0, 1, [-1, 1], [1, 1]], [1, 0, [1, 1], [1, -1]], [0, -1, [1, -1], [-1, -1]], [-1, 0, [-1, -1], [-1, 1]]] as [number, number, number[], number[]][]) {
    const first = v.length / 5
    for (let i = 0; i <= steps; i++) v.push(i / steps, ...a, nx, ny, i / steps, ...b, nx, ny)
    for (let i = 0; i < steps; i++) { const q = first + i * 2; e.push(q, q + 1, q + 2, q + 1, q + 3, q + 2) }
  }
  return { v: new Float32Array(v), e: new Uint16Array(e) }
}

/** Bir değeri bulunduğu yerden yumuşakça yenisine götürür. */
function way() {
  let from = 0, to = 0, at = 0, ms = 1
  const now = () => from + (to - from) * soft(clamp((performance.now() - at) / ms))
  return { now, to(x: number, duration: number, delay = 0) { from = now(); to = x; ms = duration; at = performance.now() + delay } }
}

/** @param edge Yazı alanının sağ kenarı (geniş ekran) ya da üst kenarı (dar ekran), piksel. */
export function createForest(canvas: HTMLCanvasElement, dark: boolean, edge: () => DOMRect | undefined): Forest | null {
  const ask = { antialias: true, alpha: false, powerPreference: 'low-power' as const }
  const gl = (canvas.getContext('webgl2', { ...ask, failIfMajorPerformanceCaveat: true }) ?? canvas.getContext('webgl2', ask)) as WebGL2RenderingContext | null
  if (!gl) return null
  const card = gl.getExtension('WEBGL_debug_renderer_info'), cpu = /swiftshader|llvmpipe|softpipe|software|basic render/i.test(String(gl.getParameter(card ? card.UNMASKED_RENDERER_WEBGL : gl.RENDERER)))
  const made = gl.createProgram()
  for (const [kind, text] of [[gl.VERTEX_SHADER, VERTEX], [gl.FRAGMENT_SHADER, FRAGMENT]] as const) { const s = gl.createShader(kind)!; gl.shaderSource(s, text); gl.compileShader(s); gl.attachShader(made, s) }
  gl.linkProgram(made)
  if (!gl.getProgramParameter(made, gl.LINK_STATUS)) { console.warn('login forest', gl.getProgramInfoLog(made)); return null }
  const names = new Map<string, WebGLUniformLocation | null>(), at = (n: string) => { if (!names.has(n)) names.set(n, gl.getUniformLocation(made, n)); return names.get(n)! }

  const calm = matchMedia('(prefers-reduced-motion: reduce)')
  let saved = NaN
  try { saved = parseInt(sessionStorage.getItem(KEY) ?? '') } catch { /* gizli sekme */ }
  const cores = navigator.hardwareConcurrency || 8, memory = (navigator as { deviceMemory?: number }).deviceMemory ?? 8
  let level = cpu ? STILL : saved >= 0 && saved <= STILL ? saved : cores <= 2 || memory <= 2 ? 2 : cores <= 4 || memory <= 4 || matchMedia('(pointer: coarse)').matches ? 1 : 0
  let held = false
  const still = () => held || calm.matches || level === STILL, look = () => LEVELS[Math.min(level, STILL - 1)]

  const shape = gl.createVertexArray(), corners = gl.createBuffer(), order = gl.createBuffer(), lines = gl.createBuffer()
  gl.bindVertexArray(shape); gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, order)
  gl.bindBuffer(gl.ARRAY_BUFFER, corners); gl.enableVertexAttribArray(0); gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 20, 0); gl.enableVertexAttribArray(1); gl.vertexAttribPointer(1, 2, gl.FLOAT, false, 20, 12)
  gl.bindBuffer(gl.ARRAY_BUFFER, lines)
  for (const [i, size, from] of [[2, 4, 0], [3, 4, 16], [4, 3, 32]]) { gl.enableVertexAttribArray(i); gl.vertexAttribPointer(i, size, gl.FLOAT, false, 44, from); gl.vertexAttribDivisor(i, 1) }
  let built = -1, count = 0, points = 0
  const build = () => {
    if (built === level) return
    built = level
    const a = arc(look().steps), d = grow(look().trees)
    gl.bindBuffer(gl.ARRAY_BUFFER, corners); gl.bufferData(gl.ARRAY_BUFFER, a.v, gl.STATIC_DRAW); gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, a.e, gl.STATIC_DRAW)
    gl.bindBuffer(gl.ARRAY_BUFFER, lines); gl.bufferData(gl.ARRAY_BUFFER, d, gl.STATIC_DRAW)
    points = a.e.length; count = d.length / 11
  }

  const mouse = { x: 0, y: 0, z: 0, tx: 0, ty: 0, tz: 0, cx: 0, cy: 0 }, waves: { at: number; power: number }[] = [], born = performance.now()
  const open = way(), climb = way(), dive = way(), hole = way(), turn = way(), bad = way()
  let spin = 0, last = 0, shook = -1e9, rolled = 0, waiting = false, request = 0, stopped = false, colors = COLORS[dark ? 'dark' : 'light'], light = dark ? 0 : 1, entering: (() => void) | null = null, times: number[] = []
  const matrix = new Float32Array(16)

  const lookFrom = (eye: number[], to: number[], ratio: number, x: number, y: number) => {
    const back = unit(eye.map((v, i) => v - to[i])), right = unit(cross([0, 1, 0], back)), up = cross(back, right), f = 1 / Math.tan(.34), near = .12, far = 90
    const view = [right[0], up[0], back[0], 0, right[1], up[1], back[1], 0, right[2], up[2], back[2], 0, -dot(right, eye), -dot(up, eye), -dot(back, eye), 1]
    const lens = [f / ratio, 0, 0, 0, 0, f, 0, 0, -x, -y, (far + near) / (near - far), -1, 0, 0, (2 * far * near) / (near - far), 0]
    for (let c = 0; c < 4; c++) for (let r = 0; r < 4; r++) { let sum = 0; for (let k = 0; k < 4; k++) sum += lens[k * 4 + r] * view[c * 4 + k]; matrix[c * 4 + r] = sum }
  }

  function draw(now: number) {
    const quiet = still(), dt = Math.min(.05, (now - last) / 1000), life = (now - born) / 1000
    last = now; build()
    const px = Math.min(devicePixelRatio || 1, look().pixels), W = Math.round(innerWidth * px), H = Math.round(innerHeight * px)
    if (canvas.width !== W || canvas.height !== H) { canvas.width = W; canvas.height = H }
    const ease = 1 - Math.exp(-dt * 6)
    mouse.x += (mouse.tx - mouse.x) * ease; mouse.y += (mouse.ty - mouse.y) * ease; mouse.z += (mouse.tz - mouse.z) * ease; mouse.cx += (mouse.tx - mouse.cx) * ease * .5; mouse.cy += (mouse.ty - mouse.cy) * ease * .5
    const o = open.now(), up = climb.now(), down = dive.now(), phone = innerWidth <= 860, ratio = W / H, intro = quiet ? 1 : clamp(life / 2.8), free = quiet ? 0 : 1 - up
    if (!quiet) spin += dt * (.05 + turn.now() * 1.5)
    if (waiting && now - rolled > 620) { rolled = now; waves.push({ at: now, power: .8 }) }

    // Yandan başlar, ağacın çevresinden tepeye döner, sonra halkaların içine iner
    const mix = (a: number, b: number) => a + (b - a) * up, side = (-.16 + mouse.cx * .07 * free + (quiet ? 0 : Math.sin(life * .11) * .035) + up * 1.5), lift = mix(.07 + mouse.cy * -.025 * free + (1 - intro) ** 3 * .16, Math.PI / 2 - .004)
    // Dar ekranda ağaç formun üstünde kalan yere sığar
    const form = edge(), room = phone ? clamp((form?.top ?? innerHeight * .45) / innerHeight) || .2 : 1, near = phone ? Math.max(8.9 / (.707 * room), 7.2 / (.707 * ratio)) : 16.2 * Math.max(1, 1.45 / ratio)
    const reach = mix(near + (1 - intro) ** 3 * 5, 15.5), aim = mix(phone ? 3.9 : 3.55, 3.2)
    const eye = [Math.sin(side) * Math.cos(lift) * reach, aim + Math.sin(lift) * reach - down * 18.4, Math.cos(side) * Math.cos(lift) * reach], to = [0, aim - down * 18.4, 0]
    lookFrom(eye, to, ratio, (phone ? 0 : .36) * (1 - up), (phone ? 1 - room : -.02) * (1 - up))

    const c = colors, g = rgb(c.ground)
    gl!.viewport(0, 0, W, H); gl!.clearColor(g[0], g[1], g[2], 1); gl!.clear(gl!.COLOR_BUFFER_BIT | gl!.DEPTH_BUFFER_BIT); gl!.enable(gl!.DEPTH_TEST)
    gl!.useProgram(made); gl!.bindVertexArray(shape)
    const one = (n: string, v: number) => gl!.uniform1f(at(n), v)
    gl!.uniformMatrix4fv(at('vp'), false, matrix)
    one('t', quiet ? 9 : life); one('spin', spin); one('intro', intro); one('open', o); one('hollow', hole.now()); one('bad', bad.now()); one('ratio', ratio); one('clear', up); one('light', light); one('far', reach - 4)
    one('shake', quiet ? 0 : Math.max(0, 1 - (now - shook) / 520) ** 2)
    gl!.uniform3f(at('mouse'), mouse.x, -mouse.y, quiet ? 0 : mouse.z * free)
    while (waves.length && now - waves[0].at > 2600) waves.shift()
    while (waves.length > 8) waves.shift()
    gl!.uniform1i(at('waves'), quiet ? 0 : waves.length)
    if (waves.length) gl!.uniform2fv(at('wave'), waves.flatMap((w) => { const s = (now - w.at) / 1000; return [s, w.power * Math.max(0, 1 - s / 2.6) ** 1.6] }))
    gl!.uniform3fv(at('eye'), eye)
    for (const n of ['ground', 'deep', 'leaf', 'tip', 'amber', 'alarm'] as const) gl!.uniform3fv(at(n), rgb(c[n]))
    // Dar ekranda yazı alanının üst kenarı, geniş ekranda sağ kenarı
    if (phone) { const y = (innerHeight - (form?.top ?? innerHeight * .4)) * px; gl!.uniform4f(at('veil'), y - 10 * px, y + 90 * px, 0, 1) } else { const x = (form?.right ?? innerWidth * .36) * px; gl!.uniform4f(at('veil'), x - 10 * px, x + 260 * px, 0, 0) }
    gl!.drawElementsInstanced(gl!.TRIANGLES, points, gl!.UNSIGNED_SHORT, 0, count)
    if (entering && down > .5) { entering(); entering = null }
  }

  function tick(now: number) {
    request = 0
    if (stopped || document.hidden) return
    const gap = now - last
    draw(now)
    if (still()) return
    // Ortanca kare süresi uzunsa bir düzey iner; iniş sırasında dokunulmaz
    if (!entering && last && gap < 1000) {
      times.push(gap)
      if (times.length >= 45) { const m = times.sort((a, b) => a - b)[22]; times = []; if (m > 27) { level = Math.min(STILL, level + (m > 60 ? 2 : 1)); try { sessionStorage.setItem(KEY, String(level)) } catch { /* gizli sekme */ } } }
    }
    next()
  }
  const next = () => { if (!request && !stopped) request = requestAnimationFrame(tick) }
  const wake = () => { if (document.hidden) return; times = []; last = performance.now(); next() }
  const move = (e: PointerEvent) => { if (still() || e.pointerType === 'touch') return; mouse.tx = (e.clientX / innerWidth) * 2 - 1; mouse.ty = (e.clientY / innerHeight) * 2 - 1; if (mouse.z < .02) { mouse.x = mouse.tx; mouse.y = mouse.ty } mouse.tz = (e.target as Element | null)?.closest?.('form') ? 0 : 1 }
  const leave = () => { mouse.tz = 0 }, lost = (e: Event) => { e.preventDefault(); stop() }
  const press = (e: PointerEvent) => { if (!(e.target as Element | null)?.closest?.('form')) waves.push({ at: performance.now(), power: 1.3 }) }
  addEventListener('pointermove', move, { passive: true }); addEventListener('pointerdown', press, { passive: true }); addEventListener('resize', wake); calm.addEventListener('change', wake); document.addEventListener('visibilitychange', wake); document.documentElement.addEventListener('pointerleave', leave); canvas.addEventListener('webglcontextlost', lost)
  next()

  function stop() {
    if (stopped) return
    stopped = true; cancelAnimationFrame(request)
    removeEventListener('pointermove', move); removeEventListener('pointerdown', press); removeEventListener('resize', wake); calm.removeEventListener('change', wake); document.removeEventListener('visibilitychange', wake); document.documentElement.removeEventListener('pointerleave', leave); canvas.removeEventListener('webglcontextlost', lost)
    entering?.(); gl!.getExtension('WEBGL_lose_context')?.loseContext()
  }
  return {
    stop,
    pulse: (power = .75) => { waves.push({ at: performance.now(), power }) },
    fail: (on) => { bad.to(on ? 1 : 0, still() ? 1 : on ? 180 : 500, still() ? -9 : 0); if (on) shook = performance.now(); if (still()) next() },
    hold: (on) => { held = on; wake() },
    wait: (on) => { waiting = on; turn.to(on ? 1 : 0, 600) },
    theme: (d) => { colors = COLORS[d ? 'dark' : 'light']; light = d ? 0 : 1; next() },
    enter: () => new Promise<void>((done) => {
      if (stopped || still() || document.hidden) return done()
      entering = done; waiting = false; turn.to(.5, 800); open.to(1, 1200, 250); climb.to(1, 1500); hole.to(1, 1150, 1350); dive.to(1, 1250, 1400)
      // Tuş ya da tıklama geçişi atlar; kare gelmezse de giriş beklemez
      const skip = (e: Event) => { if ((e as KeyboardEvent).repeat) return; removeEventListener('pointerdown', skip); removeEventListener('keydown', skip); done() }
      addEventListener('pointerdown', skip); addEventListener('keydown', skip); setTimeout(skip, 3200, new Event('late'))
    }),
  }
}
