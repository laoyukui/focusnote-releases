#!/usr/bin/env bash
# 一键构建安装包：发布程序 → 清理调试符号 → 生成图片 → 编译安装包
#
# 用法：bash tools/build-installer.sh
# 产物：发布/焦点笔记-Setup-<版本>.exe（免管理员、中文界面、自带卸载）
#
# 编译器是 Inno Setup 6.2.2，已随项目放在 tools/inno/（12MB），不需要另行安装。
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PUBLISH="$ROOT/发布/焦点笔记"
PY="C:/Users/laoyu/.workbuddy/binaries/python/versions/3.13.12/python.exe"
ISCC="$ROOT/tools/inno/ISCC.exe"
# 系统重装后 dotnet SDK 装在用户目录，不在全局 PATH 里
export PATH="$HOME/dotnet:$USERPROFILE/dotnet:$PATH"

# 已运行的程序会锁住 FocusNote.dll，导致 publish 覆盖失败
taskkill //F //IM FocusNote.exe >/dev/null 2>&1 || true

# 图标与向导配图已有现成资源（重装系统后 Pillow 不在，生成脚本跑不了）。
# 若将来要重绘，先装 Pillow，再手动执行 tools/make-icon.py 与 make-wizard-images.py。
echo "[1/4] 检查图标与向导配图（使用现成资源）"
for f in "$ROOT/src/FocusNote/Assets/app.ico" "$ROOT/installer/wizard-large.bmp" "$ROOT/installer/wizard-small.bmp"; do
  [ -f "$f" ] || { echo "缺少资源：$f"; exit 1; }
done
ls -lh "$ROOT/src/FocusNote/Assets/app.ico" "$ROOT/installer/wizard-large.bmp" | tail -2

echo "[2/4] 发布自包含程序 → $PUBLISH"
if ! dotnet publish "$ROOT/src/FocusNote" \
  -c Release -p:Platform=x64 -r win-x64 --self-contained \
  -p:DebugType=None -p:DebugSymbols=false \
  -o "$PUBLISH" > /tmp/focusnote-publish.log 2>&1; then
  echo "publish 失败，日志末尾："
  tail -60 /tmp/focusnote-publish.log
  exit 1
fi
tail -3 /tmp/focusnote-publish.log

echo "[3/4] 清理调试符号（约 85MB 的 libSkiaSharp.pdb，运行不需要）"
find "$PUBLISH" -name '*.pdb' -delete
du -sh "$PUBLISH"

echo "[4/4] 编译安装包（LZMA2 最高压缩，约 1~2 分钟）"
# Inno Setup 按 ANSI 读 .iss，文件掉了 UTF-8 BOM 就会把中文路径读成乱码，
# 报 "No files found matching ...\鍙戝竷\鐒︾偣绗旇\*" —— 用脚本重写 iss 时必检。
"$PY" - "$ROOT/installer/焦点笔记.iss" <<'PY'
import io, sys
p = sys.argv[1]
raw = io.open(p, 'rb').read()
if not raw.startswith(b'\xef\xbb\xbf'):
    io.open(p, 'wb').write(b'\xef\xbb\xbf' + raw)
    print('  .iss 缺 BOM，已补回')
PY

rm -f "$ROOT/发布/焦点笔记-Setup-"*.exe
"$ISCC" "$ROOT/installer/焦点笔记.iss" | grep -E "Successful|Error|aborted" | tail -3

ls -lh "$ROOT/发布/焦点笔记-Setup-"*.exe

echo "[5/5] 生成在线更新清单 update.json（上传前把 url 换成真实直链）"
"$PY" "$ROOT/tools/make-update-manifest.py" | sed -n '1,7p'

echo "完成"
