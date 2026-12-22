# -*- coding: utf-8 -*-
"""离线复现 MainWindow.Ink.RebuildFreeRibbon 的边界算法，检测：
   1) 左右边界折线自交（-> Nonzero 填充绕数抵消 -> 白点/掉墨）
   2) 起笔第一个点的法线方向是否跟随第一笔方向（-> 起笔锯齿）
对比「因果切向」(1.2.9) 与「中心差分」(1.2.10) 两种算法。
"""
import math

INV_SQRT2 = 0.7071067811865476

def seg_inter(a, b, c, d):
    """线段 ab 与 cd 是否严格相交（排除端点接触）。"""
    def cross(o, p, q):
        return (p[0]-o[0])*(q[1]-o[1]) - (p[1]-o[1])*(q[0]-o[0])
    d1, d2 = cross(a,b,c), cross(a,b,d)
    d3, d4 = cross(c,d,a), cross(c,d,b)
    eps = 1e-9
    if abs(d1)<eps or abs(d2)<eps or abs(d3)<eps or abs(d4)<eps:
        return False
    return (d1>0) != (d2>0) and (d3>0) != (d4>0)

def build(pts, widths, mode, calligraphy=False, a=0.0, b=0.0):
    n = len(pts)
    L, R, RR = [], [], []
    for i in range(n):
        if mode == 'causal':
            sx = sy = 0.0
            lo = max(0, i-3)
            for j in range(lo, i):
                ddx = pts[j+1][0]-pts[j][0]; ddy = pts[j+1][1]-pts[j][1]
                dl = math.hypot(ddx, ddy)
                if dl > 1e-4:
                    sx += ddx/dl; sy += ddy/dl
            if sx == 0 and sy == 0: sx, sy = 1, 0
        else:  # center
            if n == 1: sx, sy = 1, 0
            elif i == 0:
                sx = pts[1][0]-pts[0][0]; sy = pts[1][1]-pts[0][1]
            elif i < n-1:
                sx = pts[i+1][0]-pts[i-1][0]; sy = pts[i+1][1]-pts[i-1][1]
            else:
                sx = pts[i][0]-pts[i-1][0]; sy = pts[i][1]-pts[i-1][1]
            if sx == 0 and sy == 0: sx, sy = 1, 0
        sl = math.hypot(sx, sy); ux, uy = sx/sl, sy/sl
        r = max(0.4, widths[i]*0.5)
        if calligraphy:
            proj = (ux-uy)*INV_SQRT2
            perp2 = 1.0 - proj*proj
            raw = math.sqrt(a*a*proj*proj + b*b*perp2)
            r = raw if i == 0 else RR[i-1]*0.55 + raw*0.45
            r = min(max(r, min(a,b)*0.8), max(a,b)*1.1)
        RR.append(r)
        L.append((pts[i][0]-uy*r, pts[i][1]+ux*r))
        R.append((pts[i][0]+uy*r, pts[i][1]-ux*r))
    return L, R

def count_self_intersect(L, R):
    """带子闭合多边形 left[0..n-1] + right[n-1..0] 的非相邻边相交数。"""
    poly = L + list(reversed(R))
    n = len(poly)
    cnt = 0
    for i in range(n):
        for j in range(i+2, n):
            if i == 0 and j == n-1: continue  # 闭合处相邻
            if seg_inter(poly[i], poly[(i+1)%n], poly[j], poly[(j+1)%n]):
                cnt += 1
    return cnt

def shape_circle(cx, cy, rad, k=24):
    return [(cx+rad*math.cos(2*math.pi*i/k), cy+rad*math.sin(2*math.pi*i/k)) for i in range(k)]

def shape_box(x, y, w, h):
    # 带圆角的方框路径（采样点）
    pts = []
    for (x0,y0,x1,y1) in [(x,y,x+w,y),(x+w,y,x+w,y+h),(x+w,y+h,x,y+h),(x,y+h,x,y)]:
        for t in range(6):
            f = t/5
            pts.append((x0+(x1-x0)*f, y0+(y1-y0)*f))
    return pts

def shape_vsharp():
    # 急折返 V 字（最容易自交）
    pts = []
    for i in range(10): pts.append((i*4, i*4))
    for i in range(1,10): pts.append((36-i*4, 36+i*0.5))
    return pts

def shape_vertical_start():
    # 竖起笔 + 转折（测起笔方向）
    pts = [(100, 100+i*5) for i in range(8)]
    pts += [(100+j*5, 135) for j in range(1,8)]
    return pts

cases = {
    '圆形':     (shape_circle(100,100,40), 3.0, False),
    '方框90度': (shape_box(100,100,60,40),  3.0, False),
    '急折返V':  (shape_vsharp(),            3.0, False),
    '竖起笔':   (shape_vertical_start(),    3.0, False),
    '书法圆':   (shape_circle(100,100,40), 3.0, True),
}
for name,(pts,w,cal) in cases.items():
    a = b = 0
    if cal:
        cw = w/0.85
        a = max(0.4, cw*0.5); b = max(0.4, cw*0.25)
    widths = [w]*len(pts)
    c = build(pts,widths,'causal',cal,a,b)
    d = build(pts,widths,'center',cal,a,b)
    ci = count_self_intersect(*c); di = count_self_intersect(*d)
    # 起笔法线：第一笔方向 (0,1) 竖 -> 法线应水平 (±1,0)
    def normal_at0(L,R,pts):
        nx = L[0][0]-pts[0][0]; ny = L[0][1]-pts[0][1]
        return nx, ny
    n0 = normal_at0(*c[:1], pts) if False else (c[0][0][0]-pts[0][0], c[0][0][1]-pts[0][1])
    n1 = (d[0][0][0]-pts[0][0], d[0][0][1]-pts[0][1])
    print(f"{name:8s} 因果自交={ci:3d}  中心差分自交={di:3d}  "
          f"起笔法线 因果={n0} 中心={n1}")
