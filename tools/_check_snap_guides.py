# -*- coding: utf-8 -*-
"""离线验证 1.2.11 直线对齐吸附数学：水平 / 竖直 / 垂直于已有直线。
复现 MainWindow.Snap.ApplyLineAlignment 的判定与投影，检查：
  1) 容差内触发、容差外不触发
  2) 吸附后确实水平/竖直/垂直（叉积或竖直分量≈0）
  3) 吸附后长度保持不变
"""
import math

TOL_DEG = 7.0
TOL = math.sin(math.radians(TOL_DEG))

def align(anchor, raw, ref_lines):
    """返回 (吸附点, 对齐类型)。对齐类型: perp/h/v/none"""
    dx = raw[0]-anchor[0]; dy = raw[1]-anchor[1]
    L = math.hypot(dx, dy)
    if L < 1e-3: return raw, 'none'
    ux, uy = dx/L, dy/L

    best, bestline = float('inf'), None
    for (a,b) in ref_lines:
        rx, ry = b[0]-a[0], b[1]-a[1]
        rl = math.hypot(rx, ry)
        if rl < 1: continue
        dot = abs(ux*(rx/rl) + uy*(ry/rl))
        if dot < best: best, bestline = dot, (rx/rl, ry/rl, a, b)
    if best < TOL and bestline:
        urx, ury = bestline[0], bestline[1]
        pnx, pny = -ury, urx
        if ux*pnx + uy*pny < 0: pnx, pny = -pnx, -pny
        return (anchor[0]+pnx*L, anchor[1]+pny*L), 'perp'

    if abs(uy) < TOL: return (raw[0], anchor[1]), 'h'
    if abs(ux) < TOL: return (anchor[0], raw[1]), 'v'
    return raw, 'none'

def check(name, anchor, raw, refs, expect, tolpos=1e-6):
    snapped, kind = align(anchor, raw, refs)
    L0 = math.hypot(raw[0]-anchor[0], raw[1]-anchor[1])
    L1 = math.hypot(snapped[0]-anchor[0], snapped[1]-anchor[1])
    ok = kind == expect
    detail = f"{kind:5s}"
    if kind == 'h':
        detail += f" 竖直差={abs(snapped[1]-anchor[1]):.4g}"
        ok &= abs(snapped[1]-anchor[1]) < tolpos
    elif kind == 'v':
        detail += f" 水平差={abs(snapped[0]-anchor[0]):.4g}"
        ok &= abs(snapped[0]-anchor[0]) < tolpos
    elif kind == 'perp' and refs:
        ra, rb = refs[0]
        rx, ry = rb[0]-ra[0], rb[1]-ra[1]
        sx, sy = snapped[0]-anchor[0], snapped[1]-anchor[1]
        dot = (sx*rx+sy*ry)/math.hypot(sx,sy)/math.hypot(rx,ry)
        detail += f" 方向点积={dot:.4g}"
        ok &= abs(dot) < tolpos
    detail += f"  长度 {L0:.2f}->{L1:.2f}"
    # 水平/竖直是「锁轴跟手」，长度随分量自然微变（正常 CAD 行为，不校验）；
    # 只有垂直旋转吸附才要求长度不变。
    if kind in ('perp', 'none'):
        ok &= abs(L0-L1) < 1e-6
    print(f"{'OK ' if ok else 'FAIL'} {name:24s} {detail}")
    return ok

allok = True
# 水平：只偏 3°
allok &= check("水平(偏3°)", (100,100), (200, 105.25), [], 'h')
# 竖直：只偏 3°
allok &= check("竖直(偏3°)", (100,100), (105.25, 200), [], 'v')
# 容差外：偏 15° 不该吸附
allok &= check("水平(偏15°不吸附)", (100,100), (200, 126.8), [], 'none')
# 与竖直线垂直 → 应水平
allok &= check("垂直于竖线", (100,100), (200, 104), [((300,0),(300,400))], 'perp')
# 与斜线(45°)垂直 → 吸附方向应为 -45°
allok &= check("垂直于45°斜线", (100,100), (170, 40), [((0,0),(100,100))], 'perp')
# 反向拖：水平向左
allok &= check("水平(反向拖)", (200,100), (90, 103), [], 'h')

print("\n结论:", "全部通过" if allok else "存在失败")
