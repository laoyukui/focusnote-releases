# 生成在线更新用的 update.json（给腾讯云 COS / 阿里云 OSS / 任意静态空间上传）。
#
# 用法：
#   python tools/make-update-manifest.py https://你的域名/焦点笔记-Setup-1.2.1.exe
#
# 不传网址时也会生成，但 url 留占位符，记得上传前改掉。
# 输出：发布/update.json（UTF-8、无 BOM），同时打印算出来的大小 / SHA256，方便核对。
import hashlib
import io
import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ISS = os.path.join(ROOT, "installer", "焦点笔记.iss")
OUT = os.path.join(ROOT, "发布", "update.json")

raw = io.open(ISS, "rb").read().decode("utf-8-sig", "replace")
m = re.search(r'#define\s+AppVersion\s+"([^"]+)"', raw)
version = m.group(1) if m else "0.0.0"

exe = os.path.join(ROOT, "发布", f"焦点笔记-Setup-{version}.exe")
if not os.path.isfile(exe):
    print(f"找不到安装包：{exe}")
    print("请先跑 bash tools/build-installer.sh")
    sys.exit(1)

size = os.path.getsize(exe)
h = hashlib.sha256()
with open(exe, "rb") as f:
    for chunk in iter(lambda: f.read(1024 * 1024), b""):
        h.update(chunk)
digest = h.hexdigest()

url = sys.argv[1].strip() if len(sys.argv) > 1 else "https://请替换成你的安装包直链.exe"

# 从 .iss 顶部注释里抓这版的变更说明（每行以 "; " 开头），省得手工再写一遍
notes_lines = []
for line in raw.splitlines():
    s = line.strip()
    if s.startswith(f"; {version}："):
        notes_lines = [s[2:].strip()]
        continue
    if notes_lines:
        # 遇到下一个版本号就停，别把底下十几个历史版本的变更记录都塞进更新弹窗
        if re.match(r"^; \d+\.\d+\.\d+：", s):
            break
        if s.startswith("; "):
            notes_lines.append(s[2:].strip())
        elif s == ";":
            notes_lines.append("")
        else:
            break
notes = "\n".join(notes_lines).strip()
if len(notes) > 900:
    notes = notes[:900] + "\n…（完整说明见更新日志）"

data = {
    "version": version,
    "url": url,
    "notes": notes or f"焦点笔记 {version} 更新",
    "size": size,
    "sha256": digest,
    "name": os.path.basename(exe),
}

io.open(OUT, "w", encoding="utf-8", newline="\n").write(
    json.dumps(data, ensure_ascii=False, indent=2) + "\n")

print(f"已生成 {OUT}")
print(f"  version = {version}")
print(f"  size    = {size}")
print(f"  sha256  = {digest}")
print(f"  notes   = {len(notes)} 字")
print(f"  url     = {url}")
