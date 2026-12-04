# PDF 缩略图预览 + 笔尖方向 验证脚本（一把梭）。
# 流程：启动 FocusNote 打开 220 页 PDF -> 截工具栏 -> UIA 点「页面预览」
#       -> 截面板 -> UIA 点第 30 页缩略图 -> 截跳转后画布 -> 读页码标签。
# 全程不抢焦点、不模拟鼠标：截图走 PrintWindow，交互走 UIA Invoke。
# 注意：PowerShell 5.1 必须 UTF-8 BOM，否则中文注释会让解析器错位。
param(
  [string]$Title = "冠森初二②班（讲义）",
  [string]$OutDir = "C:\Users\laoyu\WorkBuddy\焦点笔记\tools",
  [string]$TargetPage = ""
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

Add-Type @'
using System;
using System.Runtime.InteropServices;
public class WinCap {
  [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
  // 注意 CharSet.Unicode：默认 Ansi 会把中文窗口名 marshal 成 GBK 字节，
  // FindWindowW 按码点解释就永远找不到窗口（ctypes 走宽字符所以没这问题）。
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string n);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
  [DllImport("user32.dll")] public static extern int GetDpiForWindow(IntPtr h);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
  [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[] buf, ref BITMAPINFOHEADER bi, uint usage);
  [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
  [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
  [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct BITMAPINFOHEADER {
    public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
    public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
    public uint biClrUsed; public uint biClrImportant; }
}
'@

[WinCap]::SetProcessDpiAwareness(2) | Out-Null

function Save-Shot([string]$Out, [int]$CropY, [int]$CropH, [IntPtr]$Hwnd) {
  $hwnd = $Hwnd
  if (-not $hwnd) { Write-Output "NO WINDOW HANDLE"; return $false }
  $rc = New-Object WinCap+RECT
  [WinCap]::GetClientRect($hwnd, [ref]$rc) | Out-Null
  $w = $rc.R - $rc.L
  $h = $rc.B - $rc.T
  $hdc = [WinCap]::GetDC($hwnd)
  $mem = [WinCap]::CreateCompatibleDC($hdc)
  $bmp = [WinCap]::CreateCompatibleBitmap($hdc, $w, $h)
  [WinCap]::SelectObject($mem, $bmp) | Out-Null
  [WinCap]::PrintWindow($hwnd, $mem, 2) | Out-Null
  $bi = New-Object WinCap+BITMAPINFOHEADER
  $bi.biSize = 40
  $bi.biWidth = $w
  $bi.biHeight = -$h
  $bi.biPlanes = 1
  $bi.biBitCount = 32
  $buf = New-Object byte[] ($w * $h * 4)
  [WinCap]::GetDIBits($mem, $bmp, 0, [System.UInt32]$h, $buf, [ref]$bi, 0) | Out-Null
  Write-Output ("capture %dx%d dibits-done" -f $w, $h)
  $shot = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $data = $shot.LockBits((New-Object System.Drawing.Rectangle(0, 0, $w, $h)), [System.Drawing.Imaging.ImageLockMode]::WriteOnly, $shot.PixelFormat)
  [System.Runtime.InteropServices.Marshal]::Copy($buf, 0, $data.Scan0, $buf.Length)
  $shot.UnlockBits($data)
  if ($CropH -gt 0) {
    $crop = $shot.Clone((New-Object System.Drawing.Rectangle(0, $CropY, $w, $CropH)), $shot.PixelFormat)
    $crop.Save($Out)
    $crop.Dispose()
  } else {
    $shot.Save($Out)
  }
  $shot.Dispose()
  [WinCap]::DeleteObject($bmp) | Out-Null
  [WinCap]::DeleteDC($mem) | Out-Null
  [WinCap]::ReleaseDC($hwnd, $hdc) | Out-Null
  return $true
}

# ---- 启动 ----
$exe = "C:\Users\laoyu\WorkBuddy\焦点笔记\src\FocusNote\bin\Release\net9.0-windows10.0.19041.0\win-x64\FocusNote.exe"
Stop-Process -Name FocusNote -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800
$p = Start-Process $exe -ArgumentList "--open-title", $Title -PassThru
Write-Output ("launched pid=" + $p.Id)
Start-Sleep -Seconds 14
if ($p.HasExited) { Write-Output ("APP EXITED code=" + $p.ExitCode); exit 1 }

$hwnd = $p.MainWindowHandle
if (-not $hwnd) { $hwnd = [WinCap]::FindWindowW($null, "焦点笔记") }
if (-not $hwnd) { Write-Output "NO MAIN WINDOW"; exit 2 }
$dpi = [WinCap]::GetDpiForWindow($hwnd)
$scale = $dpi / 96.0
Write-Output ("window hwnd=" + $hwnd + " dpi=" + $dpi)

# ---- 1. 工具栏（看笔尖方向 + 预览按钮）----
$barY = [int](40 * $scale)
$barH = [int](56 * $scale)
Save-Shot (Join-Path $OutDir "_v_bar.png") $barY $barH $hwnd | Out-Null
Write-Output "shot: _v_bar.png"

# ---- 2. UIA 点「页面预览」----
$root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
$cond = [System.Windows.Automation.PropertyCondition]::new(
  [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
  [System.Windows.Automation.ControlType]::Button)
$buttons = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
$thumbBtn = $null
foreach ($b in $buttons) {
  if ($b.Current.Name -eq "页面预览") { $thumbBtn = $b; break }
}
if (-not $thumbBtn) {
  Write-Output ("THUMB BUTTON NOT FOUND, buttons=" + $buttons.Count)
  exit 3
}
$thumbBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Write-Output "invoked: 页面预览"
Start-Sleep -Seconds 6

# ---- 3. 预览面板全图 ----
Save-Shot (Join-Path $OutDir "_v_thumbs.png") 0 0 $hwnd | Out-Null
Write-Output "shot: _v_thumbs.png"

# ---- 4. UIA 点第 30 页缩略图（ListItem，Name=页码）----
$lcond = [System.Windows.Automation.PropertyCondition]::new(
  [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
  [System.Windows.Automation.ControlType]::ListItem)
$items = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $lcond)
Write-Output ("list items=" + $items.Count)
$target = $null
$names = @()
foreach ($it in $items) {
  $names += $it.Current.Name
  if ($TargetPage) {
    if ($it.Current.Name -eq $TargetPage) { $target = $it; break }
  } elseif (-not $target -and $it.Current.Name -match "^\d+$") {
    $target = $it
  }
}
if ($names.Count -gt 0) {
  Write-Output ("first item names: " + (($names | Select-Object -First 12) -join ","))
}
if (-not $target) {
  Write-Output "no numbered item found (virtualized away?)"
} else {
  $target.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  Write-Output ("invoked item: " + $target.Current.Name)
}
Start-Sleep -Seconds 2

# ---- 5. 跳转后画布 + 页码标签 ----
Save-Shot (Join-Path $OutDir "_v_jumped.png") 0 0 $hwnd | Out-Null
Write-Output "shot: _v_jumped.png"

$tcond = [System.Windows.Automation.PropertyCondition]::new(
  [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
  [System.Windows.Automation.ControlType]::Text)
$texts = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $tcond)
foreach ($t in $texts) {
  if ($t.Current.Name -match "^\d+\s*/\s*\d+$") {
    Write-Output ("PageLabel=" + $t.Current.Name)
  }
}
Write-Output "DONE"
