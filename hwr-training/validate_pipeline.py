"""
无 torch 依赖的管线自检：验证采样 JSON 格式 + 预处理逻辑 + 字符表覆盖。
用于在安装 torch 之前先确认数据链路正确。

用法：
  python validate_pipeline.py                    # 内置自检样本
  python validate_pipeline.py --sample xxx.json  # 验证指定采样文件
"""
import json
import sys
import argparse
from pathlib import Path

HERE = Path(__file__).resolve().parent

# 内置自检样本（与 C# SelfTest 同口径，覆盖数字/字母/汉字/序号）
BUILTIN = {
    "format": "xime-handwriting-capture",
    "samples": [
        {"target": "一", "canvas": {"w": 200, "h": 200},
         "strokes": [{"t0": 0, "pts": [[30, 80, 0], [55, 80, 10], [80, 80, 20], [105, 80, 30]]}]},
        {"target": "十", "canvas": {"w": 200, "h": 200},
         "strokes": [
             {"t0": 0, "pts": [[30, 68, 0], [55, 68, 10], [80, 68, 20], [105, 68, 30]]},
             {"t0": 40, "pts": [[68, 30, 40], [68, 55, 50], [68, 80, 60], [68, 110, 70]]}]},
        {"target": "2", "canvas": {"w": 200, "h": 200},
         "strokes": [{"t0": 0, "pts": [[35, 50, 0], [50, 35, 10], [75, 35, 20], [95, 50, 30],
                                        [80, 70, 40], [45, 100, 50], [105, 100, 60]]}]},
        {"target": "A", "canvas": {"w": 200, "h": 200},
         "strokes": [
             {"t0": 0, "pts": [[30, 110, 0], [60, 30, 15], [90, 110, 30]]},
             {"t0": 40, "pts": [[45, 80, 40], [75, 80, 55]]}]},
        {"target": "①", "canvas": {"w": 200, "h": 200},
         "strokes": [{"t0": 0, "pts": [[100, 30, 0], [160, 60, 20], [160, 130, 40],
                                        [100, 160, 60], [40, 130, 80], [40, 60, 100], [100, 30, 120]]}]},
    ],
}

SEQ_LEN = 200
PER_STROKE = 8


def strokes_to_seq(strokes, per=PER_STROKE, seq_len=SEQ_LEN):
    """与 C# StrokeRecognizer.cs 严格同口径的预处理（纯 Python）。"""
    n = len(strokes)
    if n == 0:
        return None
    p = per
    if n * p > seq_len:
        p = max(2, seq_len // n)

    picked = []
    for src in strokes:
        if len(src) <= p:
            picked.append([(float(a), float(b)) for a, b in src])
            continue
        one = []
        for k in range(p):
            j = int(round(k * (len(src) - 1) / (p - 1)))
            one.append((float(src[j][0]), float(src[j][1])))
        picked.append(one)

    raw, pen = [], []
    for pk in picked:
        for pt in pk:
            raw.append(pt)
            pen.append(1.0)
        pen[-1] = 0.0

    if not raw:
        return None
    xs = [p[0] for p in raw]
    ys = [p[1] for p in raw]
    min_x, max_x = min(xs), max(xs)
    min_y, max_y = min(ys), max(ys)
    rx = max(max_x - min_x, 1.0)
    ry = max(max_y - min_y, 1.0)

    seq = []
    for i, pt in enumerate(raw):
        prev = raw[i - 1] if i > 0 else raw[0]
        seq.append([(pt[0] - min_x) / rx, (pt[1] - min_y) / ry,
                    (pt[0] - prev[0]) / rx, (pt[1] - prev[1]) / ry, pen[i]])

    arr = [[0.0] * 5 for _ in range(seq_len)]
    mask = [0.0] * seq_len
    for i in range(min(len(seq), seq_len)):
        arr[i] = seq[i]
        mask[i] = 1.0
    return arr, mask, len(seq)


def check(data, chars):
    assert data.get('format') == 'xime-handwriting-capture', '格式字段错误'
    samples = data.get('samples', [])
    print(f'样本数: {len(samples)}')
    ok = 0
    for s in samples:
        target = s.get('target')
        strokes = [[(p[0], p[1]) for p in st.get('pts', [])] for st in s.get('strokes', [])]
        strokes = [st for st in strokes if st]
        in_table = target in chars
        seq = strokes_to_seq(strokes)
        if seq is None:
            print(f'  [{target}] 空笔迹，跳过')
            continue
        arr, mask, n = seq
        # 校验特征范围
        x_vals = [r[0] for r in arr[:n]]
        y_vals = [r[1] for r in arr[:n]]
        pen_up = sum(1 for r in arr[:n] if r[4] == 0.0)
        assert min(x_vals) >= -0.01 and max(x_vals) <= 1.01, f'{target} x_norm 越界'
        assert min(y_vals) >= -0.01 and max(y_vals) <= 1.01, f'{target} y_norm 越界'
        assert pen_up == len(strokes), f'{target} 抬笔点数 {pen_up} != 笔画数 {len(strokes)}'
        assert all(v == 0.0 for v in arr[n]), f'{target} padding 未清零'
        print(f'  [{target}] 笔画={len(strokes)} 有效点={n} x_norm=[{min(x_vals):.2f},{max(x_vals):.2f}] '
              f'抬笔点={pen_up} 字符表={"✓" if in_table else "✗ 表外!"}')
        ok += 1
    print(f'验证通过: {ok} 个样本')
    return ok


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--sample', help='指定采样 JSON 文件')
    ap.add_argument('--char-index', default=str(HERE.parent / 'src' / 'FocusNote' / 'Assets' / 'HWR' / 'char_index.json'))
    args = ap.parse_args()

    doc = json.loads(Path(args.char_index).read_text(encoding='utf-8'))
    chars = doc['chars'] if isinstance(doc, dict) else doc
    print(f'字符表: {len(chars)} 类')

    if args.sample:
        data = json.loads(Path(args.sample).read_text(encoding='utf-8'))
        print(f'验证文件: {args.sample}')
    else:
        data = BUILTIN
        print('验证内置自检样本')
    check(data, chars)


if __name__ == '__main__':
    main()
