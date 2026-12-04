# 直尺开关：打开再关闭后，工具栏按钮是否还残留紫色选中块。
# 只走 UIA TogglePattern + PrintWindow 取像素，不模拟鼠标键盘。
param(
  [string]$OutDir = "C:/Users/laoyu/WorkBuddy/焦点笔记/tools",
  [string]$Exe = "C:/Users/laoyu/WorkBuddy/焦点笔记/src/FocusNote/bin/Release/net9.0-windows10.0.19041.0/win-x64/FocusNote.exe"
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

Add-Type @'
using System;
using System.Runtime.InteropServices;
public class W4 {
  [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string n);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
  [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint s, uint l, byte[] buf, ref BIH bi, uint u);
  [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
  [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
  [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
  [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
  [StructLayout(LayoutKind.Sequential)] public struct BIH {
    public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
    public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
    public uint biClrUsed; public uint biClrImportant; }
}
'@

[W4]::SetProcessDpiAwareness(2) | Out-Null

# 抓一张窗口位图，返回 Bitmap（调用方负责 Dispose）
function Grab([IntPtr]$Hwnd, [string]$Out) {
  $rc = New-Object W4+RECT
  [W4]::GetClientRect($Hwnd, [ref]$rc) | Out-Null
  $w = $rc.R - $rc.L; $h = $rc.B - $rc.T
  if ($w -le 0 -or $h -le 0) { Write-Host "grab skipped (empty client)"; return $null }
  $hdc = [W4]::GetDC($Hwnd)
  $mem = [W4]::CreateCompatibleDC($hdc)
  $bmp = [W4]::CreateCompatibleBitmap($hdc, $w, $h)
  [W4]::SelectObject($mem, $bmp) | Out-Null
  [W4]::PrintWindow($Hwnd, $mem, 2) | Out-Null
  $bi = New-Object W4+BIH
  $bi.biSize = 40; $bi.biWidth = $w; $bi.biHeight = -$h; $bi.biPlanes = 1; $bi.biBitCount = 32
  $buf = New-Object byte[] ($w * $h * 4)
  [W4]::GetDIBits($mem, $bmp, 0, [System.UInt32]$h, $buf, [ref]$bi, 0) | Out-Null
  $shot = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $data = $shot.LockBits((New-Object System.Drawing.Rectangle(0,0,$w,$h)), [System.Drawing.Imaging.ImageLockMode]::WriteOnly, $shot.PixelFormat)
  [System.Runtime.InteropServices.Marshal]::Copy($buf, 0, $data.Scan0, $buf.Length)
  $shot.UnlockBits($data)
  if ($Out) { $shot.Save($Out); Write-Host ("shot " + $w + "x" + $h + " -> " + $Out) }
  [W4]::DeleteObject($bmp) | Out-Null
  [W4]::DeleteDC($mem) | Out-Null
  [W4]::ReleaseDC($Hwnd, $hdc) | Out-Null
  return $shot
}

$exe = $Exe
Write-Output ("EXE " + (Get-Item $exe).LastWriteTime)

Stop-Process -Name FocusNote -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 700
$p = Start-Process $exe -ArgumentList "--open-first" -PassThru
Start-Sleep -Seconds 12
if ($p.HasExited) { Write-Output ("APP EXITED " + $p.ExitCode); exit 1 }

$hwnd = $p.MainWindowHandle
if (-not $hwnd) { $hwnd = [W4]::FindWindowW($null, "焦点笔记") }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)

$c2 = [System.Windows.Automation.PropertyCondition]::new(
  [System.Windows.Automation.AutomationElement]::NameProperty, "直尺")
$ruler = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c2)
if (-not $ruler) { Write-Output "RULER BUTTON NOT FOUND"; exit 1 }

$tp = $ruler.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
$bb = $ruler.Current.BoundingRectangle

# UIA 给的是屏幕坐标，截图是客户区坐标，得减掉客户区原点
$origin = New-Object W4+POINT
[W4]::ClientToScreen($hwnd, [ref]$origin) | Out-Null
Write-Output ("ruler ctrl=" + $ruler.Current.ControlType.ProgrammaticName + " rect=" +
              [int]$bb.X + "," + [int]$bb.Y + " " + [int]$bb.Width + "x" + [int]$bb.Height)
Write-Output ("state before = " + $tp.Current.ToggleState)

# 按钮左上角往里 8 像素：避开中间的图标字形，只看底色
# 采样三个点：底色靠上（避开中间图标字形），横向取中间和偏左
function Sample([System.Drawing.Bitmap]$bmp, [int]$x, [int]$y) {
  $c = $bmp.GetPixel($x, $y)
  return ("#" + $c.R.ToString("X2") + $c.G.ToString("X2") + $c.B.ToString("X2"))
}

function Probe([System.Drawing.Bitmap]$bmp, $bb) {
  $x0 = [int]$bb.X - $origin.X
  $cx = [int]($x0 + $bb.Width / 2)
  $cy = [int]$bb.Y - $origin.Y + 12
  return ("top=" + (Sample $bmp $cx $cy) + " left=" + (Sample $bmp ($x0 + 24) $cy))
}

$shot = Grab $hwnd (Join-Path $OutDir "_ruler_off0.png")
if ($shot) { Write-Output ("px off0 = " + (Probe $shot $bb)); $shot.Dispose() }

# 打开
$tp.Toggle()
Start-Sleep -Milliseconds 1300
Write-Output ("state after on = " + $tp.Current.ToggleState)
$shot = Grab $hwnd (Join-Path $OutDir "_ruler_on.png")
if ($shot) { Write-Output ("px on = " + (Probe $shot $bb)); $shot.Dispose() }

# 再关掉
$tp.Toggle()
Start-Sleep -Milliseconds 1300
Write-Output ("state after off = " + $tp.Current.ToggleState)
$shot = Grab $hwnd (Join-Path $OutDir "_ruler_off1.png")
if ($shot) { Write-Output ("px off1 = " + (Probe $shot $bb)); $shot.Dispose() }

Write-Output ("ACCENT_SOFT expected #EDECFD (highlighted), white #FFFFFF (cleared)")
if ($p.HasExited) { Write-Output "APP CRASHED" } else { Write-Output "APP ALIVE" }
Stop-Process -Name FocusNote -Force -ErrorAction SilentlyContinue
Write-Output "DONE"
