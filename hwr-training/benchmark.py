"""
模型准确率基准测试：对比微调前/后 ONNX 模型在采样集上的 Top-1 准确率。

用法：
  python benchmark.py --model <onnx路径> [--sample <采样JSON>]
  不指定 --sample 时用内置自检样本（仅链路验证，不代表真实准确率）。

输出每个样本的真值、Top-1 候选、置信度，以及总体准确率。
"""
import json
import argparse
from pathlib import Path

import numpy as np
import onnxruntime as ort

HERE = Path(__file__).resolve().parent
SEQ_LEN = 200
PER_STROKE = 8

BUILTIN = {
    "format": "xime-handwriting-capture",
    "samples": [
        {"target": "一", "strokes": [{"pts": [[30, 80], [55, 80], [80, 80], [105, 80]]}]},
        {"target": "十", "strokes": [{"pts": [[30, 68], [55, 68], [80, 68], [105, 68]]},
                                      {"pts": [[68, 30], [68, 55], [68, 80], [68, 110]]}]},
        {"target": "2", "strokes": [{"pts": [[35, 50], [50, 35], [75, 35], [95, 50],
                                             [80, 70], [45, 100], [105, 100]]}]},
        {"target": "A", "strokes": [{"pts": [[30, 110], [60, 30], [90, 110]]},
                                     {"pts": [[45, 80], [75, 80]]}]},
        {"target": "1", "strokes": [{"pts": [[60, 30], [60, 110]]}]},
        {"target": "O", "strokes": [{"pts": [[80, 30], [130, 60], [130, 110], [80, 130],
                                             [30, 110], [30, 60], [80, 30]]}]},
    ],
}


def strokes_to_seq(strokes, per=PER_STROKE, seq_len=SEQ_LEN):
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
    arr = np.zeros((seq_len, 5), dtype=np.float32)
    mask = np.zeros((seq_len,), dtype=np.float32)
    for i in range(min(len(seq), seq_len)):
        arr[i] = seq[i]
        mask[i] = 1.0
    return arr[None, ...], mask[None, ...]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--model', required=True)
    ap.add_argument('--sample')
    ap.add_argument('--char-index', default=str(HERE.parent / 'src' / 'FocusNote' / 'Assets' / 'HWR' / 'char_index.json'))
    ap.add_argument('--top', type=int, default=5)
    args = ap.parse_args()

    doc = json.loads(Path(args.char_index).read_text(encoding='utf-8'))
    chars = doc['chars'] if isinstance(doc, dict) else doc

    if args.sample:
        data = json.loads(Path(args.sample).read_text(encoding='utf-8'))
    else:
        data = BUILTIN

    sess = ort.InferenceSession(args.model, providers=['CPUExecutionProvider'])
    inames = [i.name for i in sess.get_inputs()]
    print(f'模型: {args.model}')
    print(f'输入: {inames}, 输出: {[o.name for o in sess.get_outputs()]}')
    print(f'样本: {len(data["samples"])}')
    print('-' * 60)

    correct = 0
    total = 0
    for s in data['samples']:
        target = s['target']
        strokes = [[(p[0], p[1]) for p in st.get('pts', [])] for st in s.get('strokes', [])]
        strokes = [st for st in strokes if len(st) >= 2]
        r = strokes_to_seq(strokes)
        if r is None:
            continue
        x, m = r
        feeds = {}
        for name in inames:
            feeds[name] = x if 'input' in name.lower() or name == 'input' else m
        logits = sess.run(['logits'], feeds)[0][0]
        idx = np.argsort(-logits)[:args.top]
        exp = np.exp(logits[idx] - logits[idx[0]])
        probs = exp / exp.sum()
        cands = ' '.join(f'{chars[i]}:{p:.0%}' for i, p in zip(idx, probs))
        hit = '✓' if chars[idx[0]] == target else '✗'
        if chars[idx[0]] == target:
            correct += 1
        total += 1
        print(f'{hit} 真值=[{target}]  top{args.top}: {cands}')
    print('-' * 60)
    print(f'Top-1 准确率: {correct}/{total} = {correct/max(total,1):.1%}')


if __name__ == '__main__':
    main()
