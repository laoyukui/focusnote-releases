#!/usr/bin/env bash
# 产出商店版 MSIX（身份已写死在 Package.appxmanifest：Name=46B08C83... / Publisher=CN=243886...）。
# 产物 发布/焦点笔记-Store/焦点笔记-Store.msix 可直接上传 Partner Center「创建提交 → 上传包」，
# 微软会在 ingestion 时用自己的证书重签名，无需你提供商店证书。
#
# 前置：装了 VS + 「.NET 桌面开发」工作负载（含 Windows 10/11 SDK 与 MSIX 打包支持）。
# 用法：bash tools/build-msix.sh
# 验证：侧载用 certutil -addstore TrustedPeople + Add-AppxPackage；上架直接传 msix 到商店。
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PUBLISH="$ROOT/src/FocusNote/bin/Release/net9.0-windows10.0.19041.0/win-x64/publish"
OUT="$ROOT/发布/焦点笔记-Store"
# 证书 Subject **必须**和 Package.appxmanifest 里的 Publisher 一模一样，否则签名工具
# 直接判 APPX0107「证书对不上」——0.6.0 之前用 CN=FocalNoteDev，改成商店 Publisher
# （CN=243886B3-…）之后就再也签不上了。这里的 GUID 是 Partner Center 应用标识页给的值。
CERT_SUBJECT="CN=243886B3-8707-41C1-9A0A-DB10324A61CA"

echo "[1/3] 确保签名证书在证书库里（$CERT_SUBJECT）"
# 0.6.0 起改用「证书指纹」签名，不再导出 pfx：
#   · pfx 放 %TEMP% 会被系统清理，清掉后这里误判"证书已存在、跳过"→ APPX0104；
#   · 导出 pfx 又要求 ConvertTo-SecureString 给密码，PS 5.1 不接受空串 → APPX0105。
# 证书本来就在 CurrentUser\My 且带私钥，直接让签名工具按指纹取，两个坑都绕开。
CERT_THUMB="$(powershell -NoProfile -Command "
  \$c = Get-ChildItem Cert:\CurrentUser\My | Where-Object { \$_.Subject -eq '$CERT_SUBJECT' } | Select-Object -First 1
  if (-not \$c) {
    \$c = New-SelfSignedCertificate -Type Custom -Subject '$CERT_SUBJECT' -KeyUsage DigitalSignature -FriendlyName 'FocusNote store test' -CertStoreLocation Cert:\CurrentUser\My
  }
  \$c.Thumbprint
" | tr -d '\r\n')"

if [ -z "$CERT_THUMB" ]; then
  echo "证书准备失败：拿不到指纹"
  exit 1
fi
echo "  证书指纹 $CERT_THUMB"

echo "[2/3] 发布并签名 MSIX（通过 -p:MsixPackage=true 切换，不影响 Inno 安装包流程）"
dotnet publish "$ROOT/src/FocusNote" -c Release -r win-x64 --self-contained \
  -p:MsixPackage=true \
  -p:AppxPackageSigningEnabled=true \
  -p:PackageCertificateThumbprint="$CERT_THUMB" \
  -o "$PUBLISH" 2>&1 | tail -8

echo "[3/3] 收集产物"
mkdir -p "$OUT"
# 产物落点跟着工具链走：0.6.0 起在 src/FocusNote/AppPackages/<名字>_<版本>_x64_Test/，
# 以前可能在 bin 下，两处都找、按修改时间取最新的那个（不要 head 第一个，
# 否则会拿到历史版本 0.5.x 的包）。
MSIX=$(find "$ROOT/src/FocusNote/bin" "$ROOT/src/FocusNote/AppPackages" -iname "*.msix" 2>/dev/null \
       | xargs -r ls -t 2>/dev/null | head -1)
if [ -z "$MSIX" ]; then
  echo "未生成 msix：请确认本机已装 Windows App SDK 打包组件（VS 工作负载）。也可改用 VS 的「创建应用包」向导。"
  exit 1
fi
cp "$MSIX" "$OUT/焦点笔记-Store.msix"

# 侧载测试要证书公钥（.cer 不需要密码，比 pfx 省事）
powershell -NoProfile -Command "
  \$c = Get-ChildItem Cert:\CurrentUser\My | Where-Object { \$_.Thumbprint -eq '$CERT_THUMB' }
  Export-Certificate -Cert \$c -FilePath '$(cygpath -w "$OUT/焦点笔记-测试证书.cer")' -Force | Out-Null
" >/dev/null 2>&1 || true

echo "已产出 $OUT/焦点笔记-Store.msix"
echo "侧载安装：管理员 PowerShell 执行"
echo "  certutil -addstore TrustedPeople \"$OUT\\焦点笔记-测试证书.cer\""
echo "  Add-AppxPackage \"$OUT\\焦点笔记-Store.msix\""
