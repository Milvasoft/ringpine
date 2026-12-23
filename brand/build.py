# Nihai logo dosyalarini uretir. Sembol addan bagimsizdir; ad degisirse yalniz WORD degisir.
import math, os
WORD="ringpine"
PINE, INK, AMBER, MINT = "#12805C", "#10231C", "#F2A33A", "#3FC495"
os.chdir(os.path.dirname(os.path.abspath(__file__)))
f=lambda v: f"{v:.2f}".rstrip("0").rstrip(".")
circ=lambda x,y,r: f"M{f(x-r)} {f(y)}a{r} {r} 0 1 1 {2*r} 0a{r} {r} 0 1 1 {-2*r} 0z"
def symbol(main, hit, L=110, ro=68, ri=42, rc=17, gap=12, ox=80, oy=162, split=True, bars=3):
    t=math.radians(-35); g=ro+gap; h=(2*ro-(bars-1)*gap)/bars
    q=lambda x,y: f"{f(ox+x*math.cos(t)-y*math.sin(t))} {f(oy+x*math.sin(t)+y*math.cos(t))}"
    X=lambda r,y: math.sqrt(max(r*r-y*y,0))
    o=f'<path fill="{main}" fill-rule="evenodd" d="{circ(ox,oy,ro)}{circ(ox,oy,ri)}{circ(ox,oy,rc) if rc else ""}"/>'
    def bar(y0,y1,a,b,c):
        l0,l1=(X(g,y0),X(g,y1)) if a is None else (a,a); r0,r1=(L+X(ro,y0),L+X(ro,y1)) if b is None else (b,b)
        return f'<path fill="{c}" d="M{q(l0,y0)}L{q(r0,y0)}'+(f"A{ro} {ro} 0 0 1 {q(r1,y1)}" if b is None else f"L{q(r1,y1)}")+f"L{q(l1,y1)}"+(f"A{g} {g} 0 0 0 {q(l0,y0)}Z" if a is None else "Z")+'"/>'
    for i in range(bars):
        y0=-ro+i*(h+gap); y1=y0+h
        if split and i==1: o+=bar(y0,y1,None,126,main)+bar(y0,y1,126+gap,None,hit)
        else: o+=bar(y0,y1,None,None,hit if (not split and i==1 and bars==3) else main)
    return o
# Harfler: dolu dis hatlar, stroke yok. T: x yuksekligi, B: taban, yuvarlaklar ikisini de 2,5 asar
R,W,Y,T,B=42,23,126,75,177
def word(x,c):
    ro,ri=R+W/2,R-W/2; o=[]; P=lambda d: o.append(f'<path fill="{c}" fill-rule="evenodd" d="{d}"/>')
    pt=lambda cx,cy,r,a: f"{f(cx+r*math.cos(math.radians(a)))} {f(cy+r*math.sin(math.radians(a)))}"
    def sec(cx,cy,a0,a1,ro=ro,ri=ri): l=int(a1-a0>180); return f"M{pt(cx,cy,ro,a0)}A{ro} {ro} 0 {l} 1 {pt(cx,cy,ro,a1)}L{pt(cx,cy,ri,a1)}A{ri} {ri} 0 {l} 0 {pt(cx,cy,ri,a0)}Z"
    stem=lambda l,t,b: P(f"M{f(l)} {f(t)}h{W}V{f(b)}h-{W}z")
    n,ni=48,48-W; ny=T-2.5+n  # n ve r kemeri halkadan biraz dar
    for i,ch in enumerate(WORD):
        if i: x+=8 if WORD[i-1]=="r" else {0:12,1:20,2:26}[(WORD[i-1] in "adgilmnhq")+(ch in "biklmnprh")]
        cx=x+ro
        if ch=="l": stem(x,40,B); x+=W
        elif ch=="i": stem(x,T,B); P(circ(x+W/2,46,14.5)); x+=W
        elif ch=="n": stem(x,T,B); P(sec(x+n,ny,180,360,n,ni)); stem(x+2*n-W,ny-1,B); x+=2*n
        elif ch=="r": stem(x,T,B); P(sec(x+n,ny,180,312,n,ni)); x+=n+n*math.cos(math.radians(312))
        elif ch=="k": stem(x,40,B); P(f"M{x+W-1} 118L{x+W+39} {T}H{x+W+70}L{x+W-1} 150z"); P(f"M{x+36} 124L{x+53} 106L{f(x+53+71/3**.5)} {B}H{f(x+36+53/3**.5)}z"); x+=W+70
        elif ch=="c": P(sec(cx,Y,45,315)); x+=ro+ro*.75
        elif ch=="e": P(sec(cx,Y,42,360)); P(f"M{f(cx-R)} {Y-10}H{f(cx+R)}V{Y-1}H{f(cx+ro)}V{Y+9}H{f(cx-R)}z"); x+=2*ro
        elif ch in "oagbpdq":
            P(circ(cx,Y,ro)+circ(cx,Y,ri)); x+=2*ro
            if ch=="g": stem(cx+R-W/2,T,184); P(sec(cx,182,0,150))
            if ch=="a": stem(cx+R-W/2,T,B)
            if ch=="d": stem(cx+R-W/2,40,B)
            if ch=="q": stem(cx+R-W/2,T,230)
            if ch=="b": stem(cx-R-W/2,40,B)
            if ch=="p": stem(cx-R-W/2,T,230)
        else: raise SystemExit(f"'{ch}' harfi cizilmedi")
    return "".join(o),x
def save(n,w,b,bg=""): open(n+".svg","w",encoding="utf8").write(f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {round(w)} 256" role="img" aria-label="{WORD}"><title>{WORD}</title>{bg}{b}</svg>\n')
V={"renkli":(PINE,AMBER,INK),"koyu-zemin":(MINT,AMBER,"#F4F8F6"),"siyah":("#000","#000","#000"),"beyaz":("#fff","#fff","#fff")}
SM=dict(L=112,ro=70,ri=36,rc=0,gap=18,ox=80,oy=162,split=False)
for n,(m,h,t) in V.items():
    save(f"sembol-{n}",256,symbol(m,h)); wd,x=word(292,t); save(f"yatay-{n}",x+8,symbol(m,h)+wd)
save("sembol-kucuk",256,symbol(PINE,AMBER,**SM))
save("uygulama-ikonu",256,'<g transform="translate(35.800 35.800) scale(.72)">'+symbol("#fff",AMBER)+"</g>",f'<rect width="256" height="256" rx="56" fill="{PINE}"/>')
