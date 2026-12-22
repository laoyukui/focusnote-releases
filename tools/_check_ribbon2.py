# -*- coding: utf-8 -*-
"""用 Nonzero 绕数法检测带子中心线是否被掏空（= 用户看到的白点/掉墨）。
对比因果切向(1.2.9) / 中心差分(1.2.10)，并验证「等宽笔改用 Stroke 折线」为 0 洞基准。
"""
import math
INV_SQRT2 = 0.7071067811865476

def build(pts, widths, mode, calligraphy=False, a=0.0, b=0.0):
    n = len(pts); L=[]; R=[]; RR=[]
    for i in range(n):
        if mode == 'causal':
            sx=sy=0.0; lo=max(0,i-3)
            for j in range(lo,i):
                ddx=pts[j+1][0]-pts[j][0]; ddy=pts[j+1][1]-pts[j][1]
                dl=math.hypot(ddx,ddy)
                if dl>1e-4: sx+=ddx/dl; sy+=ddy/dl
            if sx==0 and sy==0: sx,sy=1,0
        else:
            if n==1: sx,sy=1,0
            elif i==0: sx=pts[1][0]-pts[0][0]; sy=pts[1][1]-pts[0][1]
            elif i<n-1: sx=pts[i+1][0]-pts[i-1][0]; sy=pts[i+1][1]-pts[i-1][1]
            else: sx=pts[i][0]-pts[i-1][0]; sy=pts[i][1]-pts[i-1][1]
            if sx==0 and sy==0: sx,sy=1,0
        sl=math.hypot(sx,sy); ux,uy=sx/sl,sy/sl
        r=max(0.4,widths[i]*0.5)
        if calligraphy:
            proj=(ux-uy)*INV_SQRT2; perp2=1-proj*proj
            raw=math.sqrt(a*a*proj*proj+b*b*perp2)
            r=raw if i==0 else RR[i-1]*0.55+raw*0.45
            r=min(max(r,min(a,b)*0.8),max(a,b)*1.1)
        RR.append(r)
        L.append((pts[i][0]-uy*r,pts[i][1]+ux*r))
        R.append((pts[i][0]+uy*r,pts[i][1]-ux*r))
    return L+list(reversed(R))  # 闭合多边形顶点

def winding(poly, q):
    """Nonzero 绕数：q 是否在多边形内。"""
    x,y=q; wn=0
    for i in range(len(poly)):
        a=poly[i]; b=poly[(i+1)%len(poly)]
        ax,ay=a; bx,by=b
    # 重写：上面变量命名冲突
    n=len(poly)
    for i in range(n):
        ax,ay=poly[i]; bx,by=poly[(i+1)%n]
        if ay<=y:
            if by>y and (bx-ax)*(y-ay)-(x-ax)*(by-ay)>0: wn+=1
        else:
            if by<=y and (bx-ax)*(y-ay)-(x-ax)*(by-ay)<0: wn-=1
    return wn

def holes_on_centerline(pts, poly):
    """沿中心线每小段采样，统计绕数==0 的采样点比例（= 掉墨白点）。"""
    miss=0; total=0
    for i in range(len(pts)-1):
        x0,y0=pts[i]; x1,y1=pts[i+1]
        seg=max(1,int(math.hypot(x1-x0,y1-y0)/0.5))
        for k in range(seg+1):
            t=k/seg
            q=(x0+(x1-x0)*t, y0+(y1-y0)*t)
            total+=1
            if winding(poly,q)==0: miss+=1
    return miss, total

def circle(cx,cy,r,k=20):
    return [(cx+r*math.cos(2*math.pi*i/k),cy+r*math.sin(2*math.pi*i/k)) for i in range(k+1)]

def box(x,y,w,h):
    pts=[]
    corners=[(x,y),(x+w,y),(x+w,y+h),(x,y+h),(x,y)]
    for c in range(4):
        x0,y0=corners[c]; x1,y1=corners[c+1]
        for t in range(8):
            f=t/8
            pts.append((x0+(x1-x0)*f,y0+(y1-y0)*f))
    pts.append(corners[0])
    return pts

def vsharp():
    pts=[(i*4,i*4) for i in range(10)]
    pts+=[(36-i*4,36+i*1.0) for i in range(1,10)]
    return pts

def zigzag():
    pts=[]
    for i in range(24):
        pts.append((i*5, 100 + (30 if i%2 else -30)))
    return pts

def vstart():
    pts=[(100,100+i*5) for i in range(8)]
    pts+=[(100+j*5,135) for j in range(1,8)]
    return pts

cases=[('圆形',circle(100,100,40),3.0,False),
       ('方框',box(100,100,60,40),3.0,False),
       ('急折返V',vsharp(),3.0,False),
       ('锯齿笔画',zigzag(),3.0,False),
       ('竖起笔',vstart(),3.0,False),
       ('书法圆',circle(100,100,40),3.0,True)]

print(f"{'形状':10s} {'因果(1.2.9)':>16s} {'中心差分(1.2.10)':>18s}")
for name,pts,w,cal in cases:
    a=b=0
    if cal:
        cw=w/0.85; a=max(0.4,cw*0.5); b=max(0.4,cw*0.25)
    widths=[w]*len(pts)
    out=[]
    for mode in ('causal','center'):
        poly=build(pts,widths,mode,cal,a,b)
        miss,total=holes_on_centerline(pts,poly)
        out.append(f"{miss}/{total} ({100*miss/total:.1f}%)")
    print(f"{name:10s} {out[0]:>16s} {out[1]:>18s}")
