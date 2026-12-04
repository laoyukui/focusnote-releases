#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
从「封面与书法笔-新版预览.html」的 COVERS 数组生成 CoverArt.Covers.g.cs。

为什么用生成而不是手写：预览稿里的 24 张封面有近 300 个 SVG 图元，
手抄成 C# 一定会抄错坐标，而且以后改设计稿还得再抄一遍。
这份脚本保证「你预览看到的」和「应用里画出来的」是同一份数据。

用法：python tools/gen-covers.py
"""

import os
import re
import sys
import xml.etree.ElementTree as ET

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
HTML = os.path.join(ROOT, "封面与书法笔-新版预览.html")
OUT = os.path.join(ROOT, "src", "FocusNote", "Services", "CoverArt.Covers.g.cs")

INHERIT = {
    "fill",
    "stroke",
    "stroke-width",
    "stroke-dasharray",
    "stroke-linecap",
    "stroke-linejoin",
}


def num(v, default=0.0):
    try:
        return float(v)
    except (TypeError, ValueError):
        return default


def fmt(v):
    """C# 数字字面量：去掉多余的小数尾巴。"""
    if abs(v - round(v)) < 1e-9:
        return str(int(round(v)))
    return ("%.4f" % v).rstrip("0").rstrip(".")


def color(v):
    """SVG 颜色 → C# 字符串参数（none 用 null）。"""
    if v is None:
        return "null"
    v = v.strip()
    if v in ("none", "transparent", ""):
        return "null"
    if v.startswith("url("):
        return "null"  # 渐变引用，交给 GradRect 或纸底处理
    return '"%s"' % v


def dash(v):
    if not v or v.strip() in ("none", ""):
        return "null"
    parts = [fmt(num(p)) for p in v.replace(",", " ").split()]
    return "new double[] { %s }" % ", ".join(parts)


def norm_style(el, parent):
    """把 <g> 的属性往下继承，算出这个元素实际生效的样式。"""
    st = dict(parent)
    for k in INHERIT:
        if el.get(k) is not None:
            st[k] = el.get(k)
    # opacity 是连乘，不是覆盖
    own = num(el.get("opacity"), 1.0)
    st["_op"] = parent.get("_op", 1.0) * own
    st["_fillop"] = num(el.get("fill-opacity"), 1.0) * parent.get("_fillop", 1.0)
    st["_strokeop"] = num(el.get("stroke-opacity"), 1.0) * parent.get("_strokeop", 1.0)
    return st


def op_of(st):
    return st.get("_op", 1.0)


def emit(el, st, out, indent, grad=None):
    tag = el.tag.split("}")[-1]
    pad = " " * indent
    st = norm_style(el, st)
    fill = color(st.get("fill"))
    stroke = color(st.get("stroke"))
    sw = num(st.get("stroke-width"), 0.0)
    op = op_of(st)
    d = dash(st.get("stroke-dasharray"))

    if tag == "g":
        tf = el.get("transform")
        pushed = False
        if tf:
            m = re.match(r"rotate\(\s*(-?[\d.]+)[\s,]+(-?[\d.]+)[\s,]+(-?[\d.]+)\s*\)", tf)
            if m:
                out.append(
                    "%sp.PushRotate(%s, %s, %s);"
                    % (pad, fmt(num(m.group(2))), fmt(num(m.group(3))), fmt(num(m.group(1))))
                )
                pushed = True
                indent += 4
                pad = " " * indent
        for ch in el:
            emit(ch, st, out, indent)
        if pushed:
            indent -= 4
            out.append("%sp.Pop();" % (" " * indent))
        return

    if tag == "rect":
        raw_fill = (st.get("fill") or "").strip()
        args = (
            fmt(num(el.get("x"))),
            fmt(num(el.get("y"))),
            fmt(num(el.get("width"))),
            fmt(num(el.get("height"))),
        )
        if raw_fill.startswith("url(") and grad:
            # 设计稿里用渐变铺满一块（比如海上落日的天空），照着画一遍
            out.append(
                '%sp.GradRect(%s, %s, %s, %s, "%s", "%s", %s, %s);'
                % (pad, args[0], args[1], args[2], args[3], grad[0], grad[1], fmt(op), stroke or "null")
            )
            return
        out.append(
            '%sp.Rect(%s, %s, %s, %s, %s, %s, %s, %s, %s);'
            % (pad, args[0], args[1], args[2], args[3], fill, fmt(op), stroke, fmt(sw), d)
        )
    elif tag == "circle":
        out.append(
            '%sp.Circle(%s, %s, %s, %s, %s, %s, %s, %s);'
            % (
                pad,
                fmt(num(el.get("cx"))),
                fmt(num(el.get("cy"))),
                fmt(num(el.get("r"))),
                fill,
                fmt(op),
                stroke,
                fmt(sw),
                d,
            )
        )
    elif tag == "ellipse":
        out.append(
            '%sp.Ellipse(%s, %s, %s, %s, %s, %s, %s, %s, %s);'
            % (
                pad,
                fmt(num(el.get("cx"))),
                fmt(num(el.get("cy"))),
                fmt(num(el.get("rx"))),
                fmt(num(el.get("ry"))),
                fill,
                fmt(op),
                stroke,
                fmt(sw),
                d,
            )
        )
    elif tag == "polygon":
        pts = [fmt(num(p)) for p in el.get("points").replace(",", " ").split()]
        out.append(
            '%sp.Poly(new double[] { %s }, %s, %s, %s, %s, %s);'
            % (pad, ", ".join(pts), fill, fmt(op), stroke, fmt(sw), d)
        )
    elif tag == "line":
        out.append(
            '%sp.Line(%s, %s, %s, %s, %s, %s, %s, %s);'
            % (
                pad,
                fmt(num(el.get("x1"))),
                fmt(num(el.get("y1"))),
                fmt(num(el.get("x2"))),
                fmt(num(el.get("y2"))),
                stroke,
                fmt(sw),
                fmt(op),
                d,
            )
        )
    elif tag == "path":
        raw = el.get("d")
        raw = re.sub(r"\s+", " ", raw).strip()
        out.append(
            '%sp.Path("%s", %s, %s, %s, %s, %s);'
            % (pad, raw, fill, fmt(op), stroke, fmt(sw), d)
        )
    else:
        sys.stderr.write("跳过未知元素 <%s>\n" % tag)


def main():
    src = open(HTML, encoding="utf-8").read()
    covers = re.findall(
        r"\{grp:'([^']+)',\s*name:'([^']+)',\s*body:`(.*?)`\}", src, re.S
    )
    if len(covers) != 24:
        sys.stderr.write("预期 24 张封面，实际 %d 张\n" % len(covers))
        return 1

    bodies = []  # (组, 名字, 渐变A, 渐变B(可为None), [绘制行])
    for grp, name, body in covers:
        grad = re.search(
            r"\$\{g\('g\d+','(#[0-9A-Fa-f]{6})','(#[0-9A-Fa-f]{6})'", body
        )
        body = re.sub(r"\$\{g\([^)]*\)\}", "", body)
        root = ET.fromstring('<r xmlns="http://www.w3.org/2000/svg">%s</r>' % body)

        lines = []
        flat = None
        children = list(root)
        # 第一个满幅 rect 是「纸底」，交给 Background()，不在 Canvas 上重复画一遍
        if children and children[0].tag.endswith("rect"):
            e = children[0]
            if (
                num(e.get("x")) == 0
                and num(e.get("y")) == 0
                and num(e.get("width")) == 168
                and num(e.get("height")) == 238
            ):
                flat = e.get("fill")
                children = children[1:]

        grad_pair = (grad.group(1), grad.group(2)) if grad else None
        for ch in children:
            emit(ch, {}, lines, 8, grad_pair)

        if grad:
            a, b = grad.group(1), grad.group(2)
        elif flat and not flat.startswith("url("):
            a, b = flat, None
        else:
            sys.stderr.write("封面「%s」没有找到底色\n" % name)
            return 2
        bodies.append((grp, name, a, b, lines))

    out = []
    out.append("// <auto-generated>")
    out.append("//   由 tools/gen-covers.py 从「封面与书法笔-新版预览.html」生成，请勿手改。")
    out.append("//   改封面请改预览稿里的 COVERS 数组，再重跑脚本。")
    out.append("// </auto-generated>")
    out.append("")
    out.append("namespace FocusNote.Services;")
    out.append("")
    out.append("internal static partial class CoverArt")
    out.append("{")
    out.append("    private const int Count = 24;")
    out.append("")
    out.append("    /// <summary>每张封面的纸底：两端渐变色；B 为 null 表示纯色。顺序与 DrawSpec 一致。</summary>")
    out.append("    private static readonly (string A, string? B)[] Backdrops =")
    out.append("    [")
    for grp, name, a, b, _ in bodies:
        bb = "null" if b is None else '"%s"' % b
        out.append('        ("%s", %s),   // %s · %s' % (a, bb, grp, name))
    out.append("    ];")
    out.append("")

    for i, (grp, name, a, b, lines) in enumerate(bodies):
        out.append("    /// <summary>%02d · %s · %s</summary>" % (i, grp, name))
        out.append("    private static void Cover%d(Painter p)" % i)
        out.append("    {")
        out.extend(lines)
        out.append("    }")
        out.append("")

    out.append("    private static void DrawSpec(int index, Painter p)")
    out.append("    {")
    out.append("        switch (index)")
    out.append("        {")
    for i in range(len(bodies)):
        out.append("            case %d: Cover%d(p); break;" % (i, i))
    out.append("        }")
    out.append("    }")
    out.append("}")
    out.append("")

    with open(OUT, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(out))

    total = sum(len(b[4]) for b in bodies)
    print("已生成 %s" % OUT)
    print("24 张封面，共 %d 个绘制指令" % total)
    for i, (grp, name, a, b, lines) in enumerate(bodies):
        print("  %02d %-4s %-6s %s → %-6s %d 条" % (i, grp, name, a, b or "(纯色)", len(lines)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
