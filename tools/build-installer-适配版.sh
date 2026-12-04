#!/usr/bin/env bash
# 适配重装后环境的打包脚本：跳过图标生成（资源已现成），只做 publish + ISCC
set -euo pipefail

ROOT="E:/BaiduSyncdisk/焦点笔记备份/重装电脑专用-20261120/4-项目资料"
PUBLISH="$ROOT/发布/焦点笔记"
ISCC="$ROOT/tools/inno/ISCC.exe"

export HTTP_PROXY= HTTPS_PROXY= http_proxy= https_proxy= ALL_PROXY= all_proxy=
export PATH="/c/Program Files/dotnet:$PATH"

echo "[0/3] 杀掉运行中的 FocusNote.exe"
taskkill //F //IM FocusNote.exe >/dev/null 2>&1 || true

echo "[1/3] 发布自包含程序 -> $PUBLISH"
dotnet publish "$ROOT/src/FocusNote" \
  -c Release -p:Platform=x64 -r win-x64 --self-contained \
  -p:DebugType=None -p:DebugSymbols=false \
  -o "$PUBLISH" 2>&1 | tail -6

echo "[2/3] 清理调试符号"
find "$PUBLISH" -name '*.pdb' -delete
du -sh "$PUBLISH"

echo "[3/3] 编译安装包 (LZMA2)"
rm -f "$ROOT/发布/焦点笔记-Setup-"*.exe
"$ISCC" "$ROOT/installer/焦点笔记.iss" 2>&1 | grep -E "Successful|Error|aborted|Compiling|Issuer" | tail -8

echo "=== 产物 ==="
ls -lh "$ROOT/发布/焦点笔记-Setup-"*.exe
echo "DONE"
