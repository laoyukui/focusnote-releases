# 窗口缩放 / 最大化还原 后界面是否正常（拖拽区是否还在）。
# 只 SetWindowPos + PrintWindow，不模拟鼠标键盘。
param(
  [string]$Title = "",
  [string]$OutDir = "C:/Users/laoyu/WorkBuddy/焦点笔记/tools"
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

Add-Type @'
using System;
using System.Runtime.InteropServices;
public class W3 {
  [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string n);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
  [DllImport("user32.dll")] public static extern int GetDpiForWindow(IntPtr h);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
  [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint s, uint l, byte[] buf, ref BIH bi, uint u);
  [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
  [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
  [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct BIH {
    public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
    public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
    public uint biClrUsed; public uint biClrImportant; }
}
'@

[W3]::SetProcessDpiAwareness(2) | Out-Null

function Shot([string]$Out, [IntPtr]$Hwnd) {
  $rc = New-Object W3+RECT
  [W3]::GetClientRect($Hwnd, [ref]$rc) | Out-Null
  $w = $rc.R - $rc.L; $h = $rc.B - $rc.T
  if ($w -le 0 -or $h -le 0) { Write-Output "shot skipped (empty client)"; return }
  $hdc = [W3]::GetDC($Hwnd)
  $mem = [W3]::CreateCompatibleDC($hdc)
  $bmp = [W3]::CreateCompatibleBitmap($hdc, $w, $h)
  [W3]::SelectObject($mem, $bmp) | Out-Null
  [W3]::PrintWindow($Hwnd, $mem, 2) | Out-Null
  $bi = New-Object W3+BIH
  $bi.biSize = 40; $bi.biWidth = $w; $bi.biHeight = -$h; $bi.biPlanes = 1; $bi.biBitCount = 32
  $buf = New-Object byte[] ($w * $h * 4)
  [W3]::GetDIBits($mem, $bmp, 0, [System.UInt32]$h, $buf, [ref]$bi, 0) | Out-Null
  $shot = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $data = $shot.LockBits((New-Object System.Drawing.Rectangle(0,0,$w,$h)), [System.Drawing.Imaging.ImageLockMode]::WriteOnly, $shot.PixelFormat)
  [System.Runtime.InteropServices.Marshal]::Copy($buf, 0, $data.Scan0, $buf.Length)
  $shot.UnlockBits($data)
  $shot.Save($Out)
  $shot.Dispose()
  [W3]::DeleteObject($bmp) | Out-Null
  [W3]::DeleteDC($mem) | Out-Null
  [W3]::ReleaseDC($Hwnd, $hdc) | Out-Null
  Write-Output ("shot " + $w + "x" + $h + " -> " + $Out)
}

function Rect([IntPtr]$Hwnd) {
  $r = New-Object W3+RECT
  [W3]::GetWindowRect($Hwnd, [ref]$r) | Out-Null
  return ("rect " + $r.L + "," + $r.T + " " + ($r.R-$r.L) + "x" + ($r.B-$r.T))
}

$exe = "C:/Users/laoyu/WorkBuddy/焦点笔记/src/FocusNote/bin/Release/net9.0-windows10.0.19041.0/win-x64/FocusNote.exe"
Stop-Process -Name FocusNote -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600
if (-not (Test-Path $exe)) { Write-Output ("EXE MISSING: " + $exe); exit 1 }
if ([string]::IsNullOrEmpty($Title)) {
  $p = Start-Process $exe -PassThru
} else {
  $p = Start-Process $exe -ArgumentList "--open-title", $Title -PassThru
}
Start-Sleep -Seconds 13
if ($p.HasExited) { Write-Output ("APP EXITED " + $p.ExitCode); exit 1 }

$hwnd = $p.MainWindowHandle
if (-not $hwnd) { $hwnd = [W3]::FindWindowW($null, "焦点笔记") }
if (-not $hwnd) { Write-Output "NO HWND"; exit 1 }
$scale = [W3]::GetDpiForWindow($hwnd) / 96.0
Write-Output ("hwnd=" + $hwnd + " scale=" + $scale)
Write-Output (Rect $hwnd)

$SWP_NOMOVE = 0x0002
$SWP_NOZORDER = 0x0004

# 1) 缩到 900x640 逻辑像素
$w1 = [int](900 * $scale); $h1 = [int](640 * $scale)
[W3]::SetWindowPos($hwnd, [IntPtr]::Zero, 0, 0, $w1, $h1, $SWP_NOMOVE -bor $SWP_NOZORDER) | Out-Null
Start-Sleep -Milliseconds 1200
Write-Output ("after shrink: " + (Rect $hwnd))
Shot (Join-Path $OutDir "_small.png") $hwnd

# 2) 尝试缩到比下限更小，验证最小尺寸是否生效
[W3]::SetWindowPos($hwnd, [IntPtr]::Zero, 0, 0, [int](400 * $scale), [int](300 * $scale), $SWP_NOMOVE -bor $SWP_NOZORDER) | Out-Null
Start-Sleep -Milliseconds 1000
Write-Output ("after tiny: " + (Rect $hwnd))
Shot (Join-Path $OutDir "_tiny.png") $hwnd

# 3) 最大化 -> 还原，检查还原后布局
[W3]::ShowWindow($hwnd, 3) | Out-Null
Start-Sleep -Milliseconds 1500
Write-Output ("after maximize: " + (Rect $hwnd))
[W3]::ShowWindow($hwnd, 9) | Out-Null
Start-Sleep -Milliseconds 1500
Write-Output ("after restore: " + (Rect $hwnd))
Shot (Join-Path $OutDir "_restored.png") $hwnd

if ($p.HasExited) { Write-Output "APP CRASHED" } else { Write-Output "APP ALIVE" }
Write-Output "DONE"
