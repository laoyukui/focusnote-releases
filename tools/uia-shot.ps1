# 离屏截取 FocusNote 主窗口（不抢焦点、不模拟鼠标）。
# 用法：先启动 FocusNote.exe（可带 --open-first 等参数），再跑本脚本。
#   powershell -File tools/uia-shot.ps1 [-Out shot.png] [-Region x,y,w,h]
# -Region 用窗口客户区逻辑坐标（未乘 DPI），由脚本内部换算。
param(
  [string]$Out = "shot.png",
  [string]$Region = ""
)
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public class Win {
  [DllImport("shcore.dll")] public static extern bool SetProcessDpiAwareness(IntPtr v);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr h);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
  [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr h, IntPtr o);
  [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
  [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr h);
  [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr d, int dx, int dy, int w, int h, IntPtr s, int sx, int sy, uint r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
'@

[Win]::SetProcessDpiAwareness([IntPtr]2) | Out-Null

$p = Get-Process FocusNote -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { Write-Output "NO_WINDOW"; exit 1 }
$hwnd = $p.MainWindowHandle

$rc = New-Object Win+RECT
[Win]::GetClientRect($hwnd, [ref]$rc) | Out-Null
$cw = $rc.R - $rc.L; $ch = $rc.B - $rc.T

$hdcSrc = [Win]::CreateCompatibleDC([IntPtr]0)
$hbmp = [Win]::CreateCompatibleBitmap($hdcSrc, $cw, $ch)
$hold = [Win]::SelectObject($hdcSrc, $hbmp)
[Win]::PrintWindow($hwnd, $hdcSrc, 2) | Out-Null

$hdcDst = [Win]::CreateCompatibleDC([IntPtr]0)
$sx = 0; $sy = 0; $dw = $cw; $dh = $ch
if ($Region -ne "") {
  $parts = $Region.Split(",")
  $sx = [int]$parts[0]; $sy = [int]$parts[1]; $dw = [int]$parts[2]; $dh = [int]$parts[3]
}
$hbmp2 = [Win]::CreateCompatibleBitmap($hdcDst, $dw, $dh)
$hold2 = [Win]::SelectObject($hdcDst, $hbmp2)
[Win]::BitBlt($hdcDst, 0, 0, $dw, $dh, $hdcSrc, $sx, $sy, 0xC000CA) | Out-Null
[Win]::SelectObject($hdcSrc, $hold) | Out-Null

$bmp = [System.Drawing.Bitmap]::FromHbitmap($hbmp2)
$savePath = $Out
if (-not [System.IO.Path]::IsPathRooted($savePath)) { $savePath = Join-Path (Get-Location) $Out }
$bmp.Save($savePath)
$bmp.Dispose()
[Win]::SelectObject($hdcDst, $hold2) | Out-Null
[Win]::DeleteObject($hbmp) | Out-Null
[Win]::DeleteObject($hbmp2) | Out-Null
[Win]::DeleteDC($hdcSrc) | Out-Null
[Win]::DeleteDC($hdcDst) | Out-Null
Write-Output ("OK " + $dw + "x" + $dh + " -> " + $Out)
