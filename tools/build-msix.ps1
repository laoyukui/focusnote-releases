# 产出商店版 MSIX（PowerShell 原生版，无需 Git Bash）。
# 身份已写死在 Package.appxmanifest：Name=46B08C83.63325D4E82AB9 / Publisher=CN=243886B3-...
# 产物 发布\焦点笔记-Store\焦点笔记-Store.msix 可直接上传 Partner Center「创建提交 → 上传包」，微软会重签名。
#
# 用法（在 Developer PowerShell / 普通 PowerShell 里）：
#   cd 到项目根目录后执行：  .\tools\build-msix.ps1
$ErrorActionPreference = "Stop"

$ROOT = (Get-Item $PSScriptRoot).Parent.FullName
$PUBLISH = Join-Path $ROOT "src\FocusNote\bin\Release\net9.0-windows10.0.19041.0\win-x64\publish"
$OUTDIR  = Join-Path $ROOT "发布\焦点笔记-Store"
$CERT_SUBJECT = "CN=FocalNoteDev"
$CERT_PFX = Join-Path $env:TEMP "focalnote-dev.pfx"

Write-Host "[1/3] 准备自签名证书（$CERT_SUBJECT）"
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $CERT_SUBJECT } | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type Custom -Subject $CERT_SUBJECT `
        -KeyUsage DigitalSignature -FriendlyName "焦点笔记商店测试" `
        -CertStoreLocation Cert:\CurrentUser\My
    $null = Export-PfxCertificate -Cert $cert.PSPath -FilePath $CERT_PFX `
        -Password (ConvertTo-SecureString -String '' -Force -AsPlainText)
    Write-Host "  证书已生成并导出到 $CERT_PFX"
} else {
    if (-not (Test-Path $CERT_PFX)) {
        $null = Export-PfxCertificate -Cert $cert.PSPath -FilePath $CERT_PFX `
            -Password (ConvertTo-SecureString -String '' -Force -AsPlainText)
    }
    Write-Host "  证书已存在，跳过生成"
}

Write-Host "[2/3] 发布并签名 MSIX（通过 -p:MsixPackage=true 切换，不影响 Inno 安装包流程）"
Push-Location $ROOT
try {
    dotnet publish "src\FocusNote" -c Release -r win-x64 --self-contained `
        -p:MsixPackage=true `
        -p:AppxPackageSigningEnabled=true `
        -p:PackageCertificateKeyFile="$CERT_PFX" `
        -p:PackageCertificatePassword="" `
        -o "$PUBLISH" 2>&1 | ForEach-Object { Write-Host $_ }
} finally {
    Pop-Location
}

Write-Host "[3/3] 收集产物"
New-Item -ItemType Directory -Force -Path $OUTDIR | Out-Null
$msix = Get-ChildItem -Path (Join-Path $ROOT "src\FocusNote\bin") -Filter *.msix -Recurse |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $msix) {
    Write-Host "未生成 msix：请确认本机已装 Windows 10/11 SDK（VS「.NET 桌面开发」工作负载自带）。" -ForegroundColor Red
    exit 1
}
Copy-Item $msix.FullName (Join-Path $OUTDIR "焦点笔记-Store.msix") -Force
Write-Host "已产出 $(Join-Path $OUTDIR '焦点笔记-Store.msix')"
Write-Host ""
Write-Host "侧载安装（验证迁移向导/数据隔离用，管理员 PowerShell）："
Write-Host "  certutil -addstore TrustedPeople ""$CERT_PFX"""
Write-Host "  Add-AppxPackage ""$(Join-Path $OUTDIR '焦点笔记-Store.msix')"""
Write-Host ""
Write-Host "上架：直接把该 msix 上传到 Partner Center「创建提交 → 上传包」（微软重签名，无需你提供证书）。"
Write-Host "⚠️ 侧载包验不了付费墙横幅，只能等上架后从商店装的包里验收。"
