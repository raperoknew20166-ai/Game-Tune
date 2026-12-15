import cairocffi as cairo, math, sys
from PIL import Image
ORANGE=(1.0,0.40,0.247); ORANGE2=(1.0,0.62,0.30)

def logo(c, x, y, s, flat=False):
    """Тот же логотип, что и в приложении (вектор 100×100), в точке x,y размером s."""
    c.save(); c.translate(x,y); c.scale(s/100,s/100)
    def rr(x0,y0,w,h,r):
        c.new_path(); c.arc(x0+r,y0+r,r,math.pi,1.5*math.pi); c.arc(x0+w-r,y0+r,r,1.5*math.pi,0)
        c.arc(x0+w-r,y0+h-r,r,0,0.5*math.pi); c.arc(x0+r,y0+h-r,r,0.5*math.pi,math.pi); c.close_path()
    rr(3,3,94,94,22)
    g=cairo.LinearGradient(0,0,0,100); g.add_color_stop_rgb(0,0.13,0.135,0.15); g.add_color_stop_rgb(1,0.06,0.065,0.075)
    c.set_source(g); c.fill_preserve(); c.set_source_rgba(1,1,1,0.10); c.set_line_width(1.2); c.stroke()
    cx,cy,R,lw=50,56,31,8.5
    c.set_line_cap(cairo.LINE_CAP_ROUND); c.set_line_width(lw)
    c.set_source_rgba(1,1,1,0.12); c.arc(cx,cy,R,math.radians(135),math.radians(405)); c.stroke()
    g2=cairo.LinearGradient(19,87,81,25); g2.add_color_stop_rgb(0,*ORANGE); g2.add_color_stop_rgb(1,*ORANGE2)
    c.set_source(g2); c.arc(cx,cy,R,math.radians(135),math.radians(330)); c.stroke()
    c.set_source_rgba(1,1,1,0.35); c.set_line_width(1.2)
    for i in range(7):
        a=math.radians(135+270*i/6)
        c.move_to(cx+math.cos(a)*(R-lw*1.25),cy+math.sin(a)*(R-lw*1.25)); c.line_to(cx+math.cos(a)*(R-lw*0.85),cy+math.sin(a)*(R-lw*0.85)); c.stroke()
    a=math.radians(315); c.set_source_rgb(0.97,0.96,0.94); c.set_line_width(5)
    c.move_to(cx,cy); c.line_to(cx+math.cos(a)*R*0.82,cy+math.sin(a)*R*0.82); c.stroke()
    c.arc(cx,cy,6.5,0,2*math.pi); c.set_source_rgb(*ORANGE); c.fill()
    c.arc(cx,cy,2.8,0,2*math.pi); c.set_source_rgb(0.08,0.08,0.09); c.fill()
    c.restore()

def text(c, s, x, y, size, rgb, weight=cairo.FONT_WEIGHT_BOLD, family="Inter", center=True, alpha=1):
    c.select_font_face(family, cairo.FONT_SLANT_NORMAL, weight); c.set_font_size(size)
    adv=c.text_extents(s)[4]; xx = x - (adv/2 if center else 0)
    c.move_to(xx,y); c.set_source_rgba(*rgb,alpha); c.show_text(s); return adv

import os
HERE=os.path.dirname(os.path.abspath(__file__))
def save_bmp(surf, path):
    import io
    buf=io.BytesIO(); surf.write_to_png(buf); buf.seek(0)
    Image.open(buf).convert("RGB").save(os.path.join(HERE,path), "BMP")

ver = sys.argv[1]
# ── Боковая картинка приветствия/завершения: 164×314 при 100 %, рисуем ×2 ──
W,H=328,628
s=cairo.ImageSurface(cairo.FORMAT_ARGB32,W,H); c=cairo.Context(s)
g=cairo.LinearGradient(0,0,0,H); g.add_color_stop_rgb(0,0.082,0.086,0.098); g.add_color_stop_rgb(1,0.055,0.058,0.066)
c.set_source(g); c.paint()
# мягкое оранжевое свечение за логотипом
rg=cairo.RadialGradient(W/2,232,10,W/2,232,230); rg.add_color_stop_rgba(0,1,0.40,0.25,0.30); rg.add_color_stop_rgba(1,1,0.40,0.25,0)
c.set_source(rg); c.paint()
# тонкая сетка-шкала по фону
c.set_line_width(1); c.set_source_rgba(1,1,1,0.035)
for i in range(1,9): c.arc(W/2,232,40+i*28,math.radians(135),math.radians(405)); c.stroke()
logo(c, W/2-88, 144, 176)
c.select_font_face("Inter",cairo.FONT_SLANT_NORMAL,cairo.FONT_WEIGHT_BOLD); c.set_font_size(46)
w1=c.text_extents("Game")[4]; w2=c.text_extents("Tune")[4]; x0=(W-w1-w2)/2
text(c,"Game",x0,412,46,(0.957,0.949,0.937),center=False); text(c,"Tune",x0+w1,412,46,ORANGE,center=False)
text(c,ver,W/2,452,20,(0.675,0.663,0.682),weight=cairo.FONT_WEIGHT_NORMAL)
text(c,"free  ·  open source",W/2,H-80,17,(0.675,0.663,0.682),weight=cairo.FONT_WEIGHT_NORMAL,alpha=0.8)
# нижняя акцентная линия
lg=cairo.LinearGradient(0,0,W,0); lg.add_color_stop_rgba(0,*ORANGE,0); lg.add_color_stop_rgba(0.5,*ORANGE,1); lg.add_color_stop_rgba(1,*ORANGE2,0)
c.set_source(lg); c.rectangle(40,H-56,W-80,3); c.fill()
save_bmp(s,"welcome.bmp")

# ── Картинка в шапке внутренних страниц: 150×57 при 100 %, ×2. Фон шапки тёмный (MUI_BGCOLOR 101113) ──
W,H=300,114
s=cairo.ImageSurface(cairo.FORMAT_ARGB32,W,H); c=cairo.Context(s)
c.set_source_rgb(0x10/255,0x11/255,0x13/255); c.paint()
rg=cairo.RadialGradient(W-57,57,4,W-57,57,90); rg.add_color_stop_rgba(0,1,0.40,0.25,0.22); rg.add_color_stop_rgba(1,1,0.40,0.25,0)
c.set_source(rg); c.paint()
logo(c, W-96-9, 9, 96)
save_bmp(s,"header.bmp")
print("ok")
