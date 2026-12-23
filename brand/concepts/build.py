# Konsept SVG'lerini uretir. Sembol yazidan bagimsizdir; ad WORD ile degisir.
import math
WORD="logback"
def svg(w,b,t): return f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {w} 256"><title>{t}</title>{b}</svg>\n'
def p(d,s,cap="butt"): return f'<path d="{d}" fill="none" stroke="#000" stroke-width="{s}" stroke-linecap="{cap}" stroke-linejoin="round"/>'
def pol(cx,cy,r,a): a=math.radians(a); return f"{cx+r*math.cos(a):.2f} {cy+r*math.sin(a):.2f}"
def arc(cx,cy,r,a0,a1): return f"M{pol(cx,cy,r,a0)}A{r} {r} 0 {1 if (a1-a0)%360>180 else 0} 1 {pol(cx,cy,r,a1)}"
def circ(cx,cy,r): return f"M{cx-r} {cy}a{r} {r} 0 1 1 {2*r} 0a{r} {r} 0 1 1 {-2*r} 0z"
# A: uzun satir geri doner, kisalir ve tek noktada biter (dolu dis hat)
A=('<path d="M46 44H166A64 64 0 0 1 166 212H126A20 20 0 0 1 126 172H166A24 24 0 0 0 166 84H46A20 20 0 0 1 46 44Z"/>'
   .replace("A64 64 0 0 1 166 212","A84 84 0 0 1 166 212").replace("A24 24 0 0 0 166 84","A44 44 0 0 0 166 84")
   +'<path d="M46 108H142A20 20 0 0 1 142 148H46A20 20 0 0 1 46 108Z" opacity="0"/><circle cx="58" cy="192" r="26"/>').replace('<path d="M46 108H142A20 20 0 0 1 142 148H46A20 20 0 0 1 46 108Z" opacity="0"/>','')
# B: kunduz, disler iki log satiri ve silueti alttan keser
B=('<path fill-rule="evenodd" d="M128 40C143 40 157 42.500 169.500 47.200A32 32 0 1 1 213.500 88.500C223 104 228 122 228 141C228 192 188 222 128 222C68 222 28 192 28 141C28 122 33 104 42.500 88.500A32 32 0 1 1 86.500 47.200C99 42.500 113 40 128 40Z'
 'M84 96a12 12 0 1 0 .01 0ZM172 96a12 12 0 1 0 .01 0Z'
 'M108 112H148A12 12 0 0 1 156.500 132.500L139 150H117L99.500 132.500A12 12 0 0 1 108 112Z'
 'M98 162H123V204H106A8 8 0 0 1 98 196ZM133 162H158V196A8 8 0 0 1 150 204H133Z"/>')
# C: kacik merkezli agac halkalari; disaridan oze tek duz yol
def C():
    P=(108,148); u=(math.cos(math.radians(-45)),math.sin(math.radians(-45))); n=(-u[1],u[0])
    def hit(c,r,d):
        ox,oy=P[0]+d*n[0]-c[0],P[1]+d*n[1]-c[1]; b=ox*u[0]+oy*u[1]; q=ox*ox+oy*oy-r*r; t=-b+math.sqrt(b*b-q)
        return P[0]+d*n[0]+t*u[0],P[1]+d*n[1]+t*u[1]
    f=lambda q:f"{q[0]:.2f} {q[1]:.2f}"
    def ring(co,ro,ci,ri,d): return f'<path d="M{f(hit(co,ro,d))}A{ro} {ro} 0 1 1 {f(hit(co,ro,-d))}L{f(hit(ci,ri,-d))}A{ri} {ri} 0 1 0 {f(hit(ci,ri,d))}Z"/>'
    h=15; o=(128,128); R0=108
    e=hit(o,R0,h); g=hit(o,R0,-h); a=(P[0]+h*n[0],P[1]+h*n[1]); b=(P[0]-h*n[0],P[1]-h*n[1])
    core=f'<path d="M{f(e)}L{f(a)}A{h} {h} 0 0 1 {f(b)}L{f(g)}A{R0} {R0} 0 0 1 {f(e)}Z"/>'
    return ring(o,R0,(126,130),81,31)+ring((117,139),61,(115,141),36,31)+core
# D: kutuk; soldaki kesit halkasi, govdesi log satirlari
def D(L=150,split=True,ro=68,ang=-35,gap=12,ri=42,rc=17,ox=82,oy=172):
    # Yatayda kurulur, koordinatlar dondurulur (transform yok). Arka uc on kesitle ayni yay.
    g=ro+gap; t=math.radians(ang); h=(2*ro-2*gap)/3
    q=lambda x,y: f"{ox+x*math.cos(t)-y*math.sin(t):.2f} {oy+x*math.sin(t)+y*math.cos(t):.2f}"
    X=lambda r,y: math.sqrt(max(r*r-y*y,0))
    o=f'<path fill-rule="evenodd" d="{circ(ox,oy,ro)}{circ(ox,oy,ri)}{circ(ox,oy,rc)}"/>'
    def bar(y0,y1,a,b):  # a,b: sol/sag kenar; None ise yay
        l0,l1=(X(g,y0),X(g,y1)) if a is None else (a,a); r0,r1=(L+X(ro,y0),L+X(ro,y1)) if b is None else (b,b)
        d=f"M{q(l0,y0)}L{q(r0,y0)}"+(f"A{ro} {ro} 0 0 1 {q(r1,y1)}" if b is None else f"L{q(r1,y1)}")+f"L{q(l1,y1)}"+(f"A{g} {g} 0 0 0 {q(l0,y0)}Z" if a is None else "Z")
        return f'<path d="{d}"/>'
    o+=bar(-ro,-ro+h,None,None)+bar(ro-h,ro,None,None)
    y0,y1=-h/2,h/2
    o+=bar(y0,y1,None,126)+bar(y0,y1,126+gap,None) if split else bar(y0,y1,None,None)
    return o
# E: ust uste kutuk yigini, biri digerlerinden farkli
def E_():
    pts=[(128,60),(89,128),(50,196),(128,196),(206,196)]
    return "".join(f'<circle cx="{x}" cy="{y}" r="35"/>' for x,y in pts)+f'<path fill-rule="evenodd" d="{circ(167,128,35)}{circ(167,128,20)}"/><circle cx="167" cy="128" r="9"/>'
# F: kilcik; satirlar omurgada birlesir ve kok nedene akar
def F():
    o='<circle cx="212" cy="128" r="28"/><path d="M36 114H172V142H36A14 14 0 0 1 36 114Z"/>'
    for x in (150,98):
        o+=p(f"M{x} 128L{x-52} 52",28,"round")+p(f"M{x} 128L{x-52} 204",28,"round")
    return o
# R: uzun satir rulo olur; log paketlenir
R_=p("M224 214H110A86 86 0 0 1 110 42A65 65 0 0 1 110 172A44 44 0 0 1 110 84A23 23 0 0 1 110 130",26,"round")
S={"g-rulo":R_,"d-kutuk":D(L=110,ox=80,oy=168),"e-yigin":E_()}
R=42;W=23;Y=126
def word(x):
    o=""
    for ch in WORD:
        if ch=="l": o+=p(f"M{x+12} 40V168",W); x+=24+19
        elif ch=="k": o+=p(f"M{x+12} 40V168",W)+p(f"M{x+74} 80L{x+20} 130M{x+38} 112L{x+80} 168",W); x+=84
        else:
            cx=x+R+12
            if ch=="c": o+=p(arc(cx,Y,R,48,312),W); x+=2*R+4+14
            else:
                o+=p(circ(cx,Y,R),W); x+=2*R+24+15
                if ch=="g": o+=p(f"M{cx+R} 80V172A{R} {R} 0 0 1 {cx-R+6} 192",W)
                if ch=="a": o+=p(f"M{cx+R} 80V168",W)
                if ch=="b": o+=p(f"M{cx-R} 40V168",W)
    return o,x
for k,b in S.items():
    open(f"{k}.svg","w").write(svg(256,b,k))
    w,x=word(300); open(f"{k}-yatay.svg","w").write(svg(round(x+10),b+w,k))
