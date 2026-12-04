"""
本地微调脚本 - 用自采笔迹个性化 ochwpro 手写识别模型。

不依赖 CASIA 数据集：直接从 userdata/ 读 xime-handwriting-capture JSON，
以 FP16 预训练权重为起点做小学习率微调，导出与焦点笔记同口径的 ONNX。

关键：预处理严格复刻 C# StrokeRecognizer.cs（每笔重采样 8 点、bbox 归一化、
跨笔差分不重置、每笔末点 pen_down=0、padding 到 200），保证训练/推理同分布。

用法：
  python finetune_local.py --verify          # 只验证环境与预处理，不训练
  python finetune_local.py --epochs 10       # 微调并导出 ONNX
  python finetune_local.py --lr 5e-5 --epochs 15
"""
import os
import sys
import json
import math
import random
import argparse
import shutil
from pathlib import Path

HERE = Path(__file__).resolve().parent
UPSTREAM = HERE / 'upstream'
sys.path.insert(0, str(UPSTREAM))

import numpy as np
import torch
import torch.nn as nn
from torch.utils.data import Dataset, DataLoader
from safetensors.torch import load_file

from ochwpro.model import StrokeTransformer

SEQ_LEN = 200
PER_STROKE = 8
NUM_CLASSES = 7356


# ── 预处理（与 C# StrokeRecognizer.cs 严格同口径）─────────
def strokes_to_seq(strokes, per=PER_STROKE, seq_len=SEQ_LEN):
    """把 [[ (x,y),... ], ...] 转成 (seq_len,5) + (seq_len,) mask。
    完全对齐 C# Recognize() 的 1~3 步。"""
    n = len(strokes)
    if n == 0:
        return None, None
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

    raw = []
    pen = []
    for pk in picked:
        for pt in pk:
            raw.append(pt)
            pen.append(1.0)
        pen[-1] = 0.0  # 每笔末点抬笔

    if not raw:
        return None, None

    xs = [p[0] for p in raw]
    ys = [p[1] for p in raw]
    min_x, max_x = min(xs), max(xs)
    min_y, max_y = min(ys), max(ys)
    rx = max(max_x - min_x, 1.0)
    ry = max(max_y - min_y, 1.0)

    seq = []
    for i, pt in enumerate(raw):
        prev = raw[i - 1] if i > 0 else raw[0]
        seq.append([
            (pt[0] - min_x) / rx,
            (pt[1] - min_y) / ry,
            (pt[0] - prev[0]) / rx,
            (pt[1] - prev[1]) / ry,
            pen[i],
        ])

    arr = np.zeros((seq_len, 5), dtype=np.float32)
    mask = np.zeros((seq_len,), dtype=np.float32)
    copy = min(len(seq), seq_len)
    for i in range(copy):
        arr[i] = seq[i]
        mask[i] = 1.0
    return arr, mask


# ── 数据增强（轻量，模拟不同书写密度/角度）──────────────
def augment_strokes(strokes, rng):
    out = []
    all_pts = [p for s in strokes for p in s]
    if not all_pts:
        return strokes
    xs = [p[0] for p in all_pts]
    ys = [p[1] for p in all_pts]
    cx = (min(xs) + max(xs)) / 2
    cy = (min(ys) + max(ys)) / 2
    span = max(max(xs) - min(xs), max(ys) - min(ys), 1.0)

    jitter = span * 0.02
    sx = rng.uniform(0.9, 1.1)
    sy = rng.uniform(0.9, 1.1)
    ang = rng.uniform(-12, 12) * math.pi / 180
    ca, sa = math.cos(ang), math.sin(ang)

    for s in strokes:
        one = []
        for x, y in s:
            x += rng.uniform(-jitter, jitter)
            y += rng.uniform(-jitter, jitter)
            x = (x - cx) * sx + cx
            y = (y - cy) * sy + cy
            x, y = (x - cx) * ca - (y - cy) * sa + cx, (x - cx) * sa + (y - cy) * ca + cy
            one.append((x, y))
        out.append(one)
    return out


# ── 数据集 ───────────────────────────────────────────────
def load_user_samples(userdata_dir, char_index):
    """读所有 userdata/*.json，返回 [(strokes, label_idx), ...]"""
    samples = []
    skipped = 0
    for path in sorted(Path(userdata_dir).glob('*.json')):
        try:
            data = json.loads(path.read_text(encoding='utf-8'))
        except Exception as e:
            print(f'  跳过 {path.name}: JSON 解析失败 {e}')
            continue
        if data.get('format') != 'xime-handwriting-capture':
            print(f'  跳过 {path.name}: 未知格式 {data.get("format")!r}')
            continue
        for s in data.get('samples', []):
            ch = s.get('target')
            if ch not in char_index:
                skipped += 1
                continue
            strokes = []
            for st in s.get('strokes', []):
                pts = [(float(p[0]), float(p[1])) for p in st.get('pts', []) if len(p) >= 2]
                if pts:
                    strokes.append(pts)
            if strokes:
                samples.append((strokes, char_index[ch]))
    print(f'  加载 {len(samples)} 个样本' + (f'，跳过 {skipped} 个表外字符' if skipped else ''))
    return samples


class UserDataset(Dataset):
    def __init__(self, samples, augment=False, seed=42):
        self.samples = samples
        self.augment = augment
        self.rng = random.Random(seed)

    def __len__(self):
        return len(self.samples)

    def __getitem__(self, i):
        strokes, label = self.samples[i]
        if self.augment:
            strokes = augment_strokes(strokes, self.rng)
        arr, mask = strokes_to_seq(strokes)
        return (torch.from_numpy(arr), torch.from_numpy(mask), label)


def collate(batch):
    xs = torch.stack([b[0] for b in batch])
    # 模型 forward 里对 mask 做 ~ 取反，必须是 bool（float 会报错）；
    # 导出 ONNX 时 dummy 也用 bool，导出的图输入声明为 float，C# 传 float 兼容。
    ms = torch.stack([b[1] for b in batch]).bool()
    ys = torch.tensor([b[2] for b in batch], dtype=torch.long)
    return xs, ms, ys


# ── 评估 ─────────────────────────────────────────────────
@torch.no_grad()
def evaluate(model, loader, device):
    model.eval()
    correct = total = 0
    for x, m, y in loader:
        x, m, y = x.to(device), m.to(device), y.to(device)
        logits = model(x, m)
        correct += (logits.argmax(1) == y).sum().item()
        total += y.size(0)
    return correct / max(total, 1)


# ── 主流程 ───────────────────────────────────────────────
def main():
    ap = argparse.ArgumentParser(description='本地微调 ochwpro 手写识别模型')
    ap.add_argument('--userdata', default=str(HERE / 'userdata'))
    ap.add_argument('--weights', default=str(UPSTREAM / 'ochwpro' / 'model_fp16.safetensors'))
    ap.add_argument('--char-index', default=str(HERE.parent / 'src' / 'FocusNote' / 'Assets' / 'HWR' / 'char_index.json'))
    ap.add_argument('--output', default=str(HERE / 'checkpoints' / 'ochwpro-finetuned.onnx'))
    ap.add_argument('--epochs', type=int, default=10)
    ap.add_argument('--lr', type=float, default=1e-4)
    ap.add_argument('--batch-size', type=int, default=32)
    ap.add_argument('--val-split', type=float, default=0.15)
    ap.add_argument('--seed', type=int, default=42)
    ap.add_argument('--verify', action='store_true', help='只验证环境与预处理')
    args = ap.parse_args()

    print(f'Python {sys.version.split()[0]} | torch {torch.__version__} | numpy {np.__version__}')
    print(f'设备: {"CUDA" if torch.cuda.is_available() else "CPU"}')

    # 字符表
    char_path = Path(args.char_index)
    if not char_path.exists():
        # 尝试工作区相对路径
        char_path = HERE.parent / 'src' / 'FocusNote' / 'Assets' / 'HWR' / 'char_index.json'
    if not char_path.exists():
        raise SystemExit(f'字符表不存在: {char_path}')
    doc = json.loads(char_path.read_text(encoding='utf-8'))
    chars = doc['chars'] if isinstance(doc, dict) else doc
    if len(chars) != NUM_CLASSES:
        print(f'警告: 字符表 {len(chars)} 类，预期 {NUM_CLASSES}')
    char_index = {c: i for i, c in enumerate(chars)}
    print(f'字符表: {len(chars)} 类 ({char_path.name})')

    # 加载样本
    samples = load_user_samples(args.userdata, char_index)
    if not samples:
        raise SystemExit('userdata 中没有可用样本。请先用「采样工具.html」采集并导出 JSON 到 userdata/ 目录。')

    # ── 验证模式 ──
    if args.verify:
        arr, mask = strokes_to_seq(samples[0][0])
        print(f'预处理验证: 样本0 label={chars[samples[0][1]]} seq={arr.shape} '
              f'有效点={int(mask.sum())} 前3行=\n{arr[:3]}')
        print('环境与预处理验证通过')
        return

    # 划分训练/验证
    rng = random.Random(args.seed)
    rng.shuffle(samples)
    n_val = max(1, int(len(samples) * args.val_split))
    n_val = min(n_val, len(samples) - 1)
    val, train = samples[:n_val], samples[n_val:]
    print(f'划分: train={len(train)}, val={len(val)}')

    train_loader = DataLoader(UserDataset(train, augment=True, seed=args.seed),
                              batch_size=args.batch_size, shuffle=True,
                              collate_fn=collate, num_workers=0)
    val_loader = DataLoader(UserDataset(val, augment=False),
                            batch_size=args.batch_size, shuffle=False,
                            collate_fn=collate, num_workers=0)

    # 加载预训练权重
    wpath = Path(args.weights)
    if not wpath.exists():
        raise SystemExit(f'权重不存在: {wpath}')
    sd = load_file(str(wpath))
    sd = {k.replace('model.', ''): v.float() for k, v in sd.items()}
    meta_path = wpath.parent / 'model_meta.json'
    meta = json.loads(meta_path.read_text(encoding='utf-8')) if meta_path.exists() else {}
    model = StrokeTransformer(
        num_classes=meta.get('num_classes', NUM_CLASSES),
        d_model=meta.get('d_model', 192),
        nhead=meta.get('nhead', 4),
        num_layers=meta.get('num_layers', 3),
        dim_feedforward=meta.get('dim_feedforward', 384),
    )
    missing, unexpected = model.load_state_dict(sd, strict=False)
    if missing:
        print(f'警告: 权重缺键 {missing[:5]}')
    if unexpected:
        print(f'警告: 多余键 {unexpected[:5]}')
    print(f'模型加载成功: {sum(p.numel() for p in model.parameters()):,} 参数')

    device = torch.device('cuda' if torch.cuda.is_available() else 'cpu')
    model = model.to(device)

    # 训练（冻结底层 + 小学习率，防灾难性遗忘）
    for name, p in model.named_parameters():
        if 'transformer.layers' in name:
            layer_idx = int(name.split('layers.')[1].split('.')[0])
            if layer_idx < 2:  # 冻结前两层
                p.requires_grad = False
    trainable = sum(p.numel() for p in model.parameters() if p.requires_grad)
    print(f'可训练参数: {trainable:,}（冻结前两层 Transformer 防遗忘）')

    criterion = nn.CrossEntropyLoss(label_smoothing=0.1)
    optimizer = torch.optim.AdamW(
        [p for p in model.parameters() if p.requires_grad],
        lr=args.lr, weight_decay=1e-4,
    )
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=args.epochs)

    best_acc = 0.0
    best_state = None
    CKPT = HERE / 'checkpoints' / 'finetuned_best.pt'
    for epoch in range(1, args.epochs + 1):
        model.train()
        tot_loss = 0.0
        n_samples = 0
        for x, m, y in train_loader:
            x, m, y = x.to(device), m.to(device), y.to(device)
            optimizer.zero_grad()
            logits = model(x, m)
            loss = criterion(logits, y)
            loss.backward()
            optimizer.step()
            tot_loss += loss.item() * y.size(0)
            n_samples += y.size(0)
        scheduler.step()
        acc = evaluate(model, val_loader, device)
        print(f'epoch {epoch:>3}/{args.epochs}  loss={tot_loss/max(n_samples,1):.4f}  '
              f'val_acc={acc:.4f}  lr={scheduler.get_last_lr()[0]:.2e}')
        if acc > best_acc or best_state is None:  # 至少保存一份，避免全错时无产物
            best_acc = max(acc, best_acc)
            best_state = {k: v.cpu().clone() for k, v in model.state_dict().items()}
            torch.save({
                'model_state_dict': best_state,
                'd_model': meta.get('d_model', 192),
                'nhead': meta.get('nhead', 4),
                'num_layers': meta.get('num_layers', 3),
                'dim_feedforward': meta.get('dim_feedforward', 384),
                'char_index': chars,
                'val_acc': best_acc,
            }, CKPT)

    if best_state is None:
        raise SystemExit('没有产生有效权重')
    model.load_state_dict(best_state)
    print(f'最佳 val_acc={best_acc:.4f}，权重已存 {CKPT.name}')

    # 导出 ONNX（与 C# 同口径：seq_len=200，input/mask/logits）
    model.eval()
    out_path = Path(args.output)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    # 包装一层：对外接收 float mask（与 C# StrokeRecognizer 传 float 一致），
    # 内部转 bool 供模型 forward 的 ~ 取反使用。导出图因此声明 float mask。
    class ExportWrapper(nn.Module):
        def __init__(self, m):
            super().__init__()
            self.m = m

        def forward(self, x, mask_float):
            return self.m(x, mask_float.bool())

    export_model = ExportWrapper(model).eval()
    dummy_x = torch.zeros(1, SEQ_LEN, 5)
    dummy_m = torch.zeros(1, SEQ_LEN, dtype=torch.float32)
    dummy_m[0, :10] = 1.0
    torch.onnx.export(
        export_model, (dummy_x, dummy_m), str(out_path),
        input_names=['input', 'mask'], output_names=['logits'],
        dynamic_axes={'input': {0: 'batch'}, 'mask': {0: 'batch'}, 'logits': {0: 'batch'}},
        opset_version=17,
    )
    print(f'ONNX 已导出: {out_path} ({out_path.stat().st_size/1024/1024:.2f} MB)')

    # 用 onnxruntime 复验
    try:
        import onnxruntime as ort
        sess = ort.InferenceSession(str(out_path), providers=['CPUExecutionProvider'])
        outs = sess.run(['logits'], {
            'input': dummy_x.numpy(),
            'mask': dummy_m.numpy().astype(np.float32),  # 导出图声明 float mask
        })
        print(f'ONNX 复验通过: 输出 shape={outs[0].shape}')
    except ImportError:
        print('未安装 onnxruntime，跳过 ONNX 复验')
    except Exception as e:
        print(f'ONNX 复验失败: {e}')

    print('\n完成。把生成的 ONNX 重命名为 ochwpro-harmony.onnx，')
    print('替换 发布/焦点笔记/Assets/HWR/ 下的同名文件，或用构建脚本重新打包。')


if __name__ == '__main__':
    main()
