#!/usr/bin/env bash
# 焦点笔记 · MSIX 商店包（Partner Center 直传）一键出包
#
#   bash tools/build-msix-store.sh            # 编译 + 出包
#   bash tools/build-msix-store.sh --no-build # 跳过编译，只重新封现有 publish 目录
#
# 为什么要手搓而不能 `dotnet publish -p:MsixPackage=true` 一步到位：
#   封包任务 WinAppSdkGenerateAppxPackageRecipe 在 dotnet 自带的 Core MSBuild 下
#   必抛 MrmSupportLibrary.GetLocation 空引用（path1 为 null）。试遍
#   AppxUseResourceIndexerApi=false / WindowsSdkPath / MrmSupportLibraryPath /
#   GenerateAppxPackageOnBuild=false / 各种 WindowsSdk* 环境变量全部无效。
#   唯一能过的是 VS 的 MSBuild.exe，但它被安全策略当 LOLBin 拦掉。
#   → 所以：publish 拿 layout，剩下三步（资源索引 / 封包 / 签名）自己来。
#
# 为什么 resources.pri 用模板而不是现生成：
#   对整个 layout 跑 makepri 会 PRI277（<indexer-config type="PRI"/> 把框架 pri 展开，
#   与同名物理文件冲突）；而只拿自己的 xbf+Assets 建索引，虽然不冲突但缺框架资源，
#   **启动必崩 0xC000027B**（实测过）。正规做法由 MSBuild 的 MrtCore 任务完成，
#   命令行复现不了 → 复用一次真打包产出的 pri，并校验新 layout 的 xbf 都被索引。
#
# 出包后必须核对（脚本已内置）：包里要有 App.xbf / MainWindow.xbf。
#   0.6.0 那个「打包成功」的包就是少了这两个，装上即崩——makeappx 返回 0 只代表压缩成功。
set -uo pipefail

# pwd -W 拿 Windows 风格路径（C:/...）：脚本里 MSYS_NO_PATHCONV=1，若用 /c/... 形式
# 传给 makeappx 会被它当成 C:\c\Users\...（0x80070003 找不到路径）
ROOT="$(cd "$(dirname "$0")/.." && { pwd -W 2>/dev/null || pwd; })"
cd "$ROOT" || exit 1

PUB="$ROOT/src/FocusNote/bin/Release/net9.0-windows10.0.19041.0/win-x64/publish"
OUT_DIR="$ROOT/发布/焦点笔记-Store"
OUT="$OUT_DIR/焦点笔记-Store.msix"
WORK="$ROOT/_msix_build"
PRI_TEMPLATE="$ROOT/tools/msix/resources.pri"

# Windows SDK 打包工具（BuildTools 里的 makeappx/signtool/makepri）
SDKX="$HOME/.nuget/packages/microsoft.windows.sdk.buildtools/10.0.26100.4654/bin/10.0.26100.0/x64"
# 签名证书：Subject 必须与 Package.appxmanifest 的 Publisher 完全一致，否则 APPX0107
CERT_SUBJ="CN=243886B3-8707-41C1-9A0A-DB10324A61CA"
THUMB="${MSIX_CERT_THUMB:-AFB90CA69FF76E5C69AA123351496BC6D4BA4ED3}"

ICONS="StoreLogo Logo SmallLogo WideLogo LargeTile SplashScreen BadgeLogo"

say() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
ok()  { printf '   \033[32mOK\033[0m   %s\n' "$*"; }
warn(){ printf '   \033[33m注意\033[0m %s\n' "$*"; }
bad() { printf '   \033[31mFAIL\033[0m %s\n' "$*"; }
die() { bad "$*"; exit 1; }

# ---------------------------------------------------------------- 环境
export PATH="/c/Program Files/dotnet:$PATH"
command -v dotnet >/dev/null || die "找不到 dotnet"
# 代理变量大小写重复会让 PowerShell 5.1 报「环境变量关键字」错
unset http_proxy https_proxy HTTP_PROXY HTTPS_PROXY ALL_PROXY all_proxy
# NUGET_PACKAGES 为空串会让 restore 报 Value cannot be null (path1)
unset NUGET_PACKAGES
# bash 调 makeappx 必须关掉路径转换，否则 /d /p 被当盘符
export MSYS_NO_PATHCONV=1

[ -d "$SDKX" ] || die "找不到 Windows SDK 打包工具：$SDKX"
for t in makeappx signtool makepri; do
  [ -x "$SDKX/$t.exe" ] || die "缺少 $t.exe"
done

mkdir -p "$WORK" "$OUT_DIR"

VER="$(grep -oE '<Version>[^<]+' src/FocusNote/FocusNote.csproj | head -1 | sed 's/<Version>//')"
AVER="$(grep -oE 'Version="[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+"' src/FocusNote/Package.appxmanifest | head -1 | sed 's/Version="//;s/"//')"
[ -n "$VER" ] || die "读不到 csproj 里的 <Version>"
[ -n "$AVER" ] || die "读不到 Package.appxmanifest 的 Version"
say "焦点笔记 MSIX · csproj=$VER · 清单=$AVER"
case "$AVER" in
  "$VER".0) ;;
  *) warn "清单版本 $AVER 与 csproj $VER 不一致（商店只看清单）" ;;
esac

# ---------------------------------------------------------------- 1. 编译发布
if [ "${1:-}" != "--no-build" ]; then
  say "1/5 发布（self-contained, win-x64）"
  # --no-restore：assets 已存在；这是绕开 NUGET_PACKAGES 空值坑的唯一解
  # 注意 -o 会清空输出目录，所以后面每一步装配都要重做
  dotnet publish src/FocusNote -c Release -r win-x64 --self-contained --no-restore -o "$PUB" > "$WORK/publish.log" 2>&1
  if [ $? -ne 0 ]; then
    grep -E "error" "$WORK/publish.log" | head -5
    die "发布失败（日志 $WORK/publish.log）"
  fi
  ok "publish 完成"
else
  say "1/5 跳过编译（--no-build）"
  [ -d "$PUB" ] || die "publish 目录不存在，不能跳过编译"
fi

[ -f "$PUB/FocusNote.exe" ] || die "layout 缺 FocusNote.exe（apphost 没链接上；先删 obj/bin 里的 FocusNote.exe 再 build）"
XBF_COUNT=$(find "$PUB" -maxdepth 1 -name '*.xbf' | wc -l | tr -d ' ')
[ "$XBF_COUNT" -gt 0 ] || die "layout 里没有 .xbf（XAML 没编译，打出来会是启动即崩的坏包）"
ok "layout: exe + $XBF_COUNT 个 xbf"

# ---------------------------------------------------------------- 2. resources.pri
say "2/5 resources.pri（模板复用 + 索引校验）"
if [ ! -f "$PRI_TEMPLATE" ]; then
  if [ -f "$OUT" ]; then
    warn "模板缺失，尝试从上一个成品包提取"
    rm -rf "$WORK/pri_extract"
    "$SDKX/makeappx.exe" unpack /p "$OUT" /d "$WORK/pri_extract" /o > /dev/null 2>&1
    [ -f "$WORK/pri_extract/resources.pri" ] || die "上一个包也取不出 resources.pri"
    mkdir -p "$(dirname "$PRI_TEMPLATE")"
    cp "$WORK/pri_extract/resources.pri" "$PRI_TEMPLATE"
  else
    die "缺 pri 模板 tools/msix/resources.pri：需先用 VS/MSBuild 真打一次包取得（见脚本头注释）"
  fi
fi
cp "$PRI_TEMPLATE" "$PUB/resources.pri"
ok "resources.pri ← 模板 $(ls -lh "$PRI_TEMPLATE" | awk '{print $5}')"

# 校验：layout 里每个 xbf 都必须在模板索引里，否则新增的 XAML 页面运行时找不到
"$SDKX/makepri.exe" dump /if "$PRI_TEMPLATE" /of "$WORK/pri_dump.xml" /o > /dev/null 2>&1
if [ -f "$WORK/pri_dump.xml" ]; then
  UNINDEXED=0
  for xbf in "$PUB"/*.xbf; do
    n="$(basename "$xbf")"
    grep -q "name=\"$n\"" "$WORK/pri_dump.xml" || { bad "模板未索引 $n"; UNINDEXED=1; }
  done
  if [ $UNINDEXED -ne 0 ]; then
    warn "模板 pri 已过期：新增了 XAML 页面。需重新真打一次包取 resources.pri 覆盖模板"
    die "pri 模板与 layout 不匹配，别上传（运行时会找不到 xbf）"
  fi
  ok "模板覆盖全部 $XBF_COUNT 个 xbf"
else
  warn "pri dump 失败，跳过索引校验"
fi

# ---------------------------------------------------------------- 3. 装配
say "3/5 装配 layout"
# 商店图标是清单引用的，普通 publish 不会拷
for f in $ICONS; do
  [ -f "src/FocusNote/Assets/$f.png" ] || die "缺图标 Assets/$f.png"
  cp "src/FocusNote/Assets/$f.png" "$PUB/Assets/$f.png"
done
ok "商店图标 7 个"

# 清单无模板变量，可直接当 AppxManifest.xml
cp src/FocusNote/Package.appxmanifest "$PUB/AppxManifest.xml"
ok "AppxManifest.xml"

# pdb 是调试符号，打进去白涨 20+ MB（125M → 103M）
PDB_N=$(find "$PUB" -maxdepth 1 -name '*.pdb' | wc -l | tr -d ' ')
find "$PUB" -maxdepth 1 -name '*.pdb' -delete
[ "$PDB_N" -gt 0 ] && ok "删除 $PDB_N 个 pdb"
# FocusNote.pri 与 resources.pri 重复索引同一批 xbf，留着是隐患（验证过的包布局里没有它）
if [ -f "$PUB/FocusNote.pri" ]; then
  mv "$PUB/FocusNote.pri" "$WORK/FocusNote.pri.from-publish"
  ok "移出 FocusNote.pri（与 resources.pri 重复索引）"
fi
rm -f "$PUB/priconfig.xml"   # 别让配置碎片混进包

# ---------------------------------------------------------------- 4. 封包
say "4/5 makeappx pack"
rm -f "$OUT"
"$SDKX/makeappx.exe" pack /d "$PUB" /p "$OUT" /o > "$WORK/pack.log" 2>&1
[ $? -eq 0 ] || { tail -6 "$WORK/pack.log"; die "makeappx 失败"; }
ok "$(ls -lh "$OUT" | awk '{print $5}') → 发布/焦点笔记-Store/焦点笔记-Store.msix"

# ---------------------------------------------------------------- 5. 签名 + 核对
say "5/5 签名并核对包内容"
"$SDKX/signtool.exe" sign /fd SHA256 /sha1 "$THUMB" /d "FocusNote" "$OUT" > "$WORK/sign.log" 2>&1
if [ $? -ne 0 ]; then
  tail -6 "$WORK/sign.log"
  printf '\n   证书指纹可能变了。查：certutil -user -store My\n   要求 Subject = %s\n   然后：MSIX_CERT_THUMB=<指纹> bash tools/build-msix-store.sh --no-build\n' "$CERT_SUBJ"
  die "签名失败"
fi
ok "已签名（自签证书，商店 ingestion 会重签）"

# 解包核对：唯一能证明「不是第二个坏包」的办法
rm -rf "$WORK/verify"
"$SDKX/makeappx.exe" unpack /p "$OUT" /d "$WORK/verify" /o > /dev/null 2>&1
MISSING=0
for f in AppxManifest.xml resources.pri App.xbf MainWindow.xbf FocusNote.exe FocusNote.dll Assets/StoreLogo.png; do
  if [ -f "$WORK/verify/$f" ]; then ok "$f"; else bad "缺失 $f"; MISSING=1; fi
done
[ $MISSING -eq 0 ] || die "包里缺文件，别上传"

printf '\n\033[1m完成\033[0m  发布/焦点笔记-Store/焦点笔记-Store.msix\n'
printf '版本 %s · %s\n' "$AVER" "$(ls -lh "$OUT" | awk '{print $5}')"
printf '上传：Partner Center → 创建提交 → 上传这个 .msix\n'
printf '自检：python tools/_smoke_layout.py（直接跑 layout 里的 exe，确认真能启动）\n'
