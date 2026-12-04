# 工具栏新增的两件工具：直尺（开关）、套索（选中态）是否到位。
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



$exe = "C:/Users/laoyu/WorkBuddy/焦点笔记/发布/焦点笔记/FocusNote.exe"
Stop-Process -Name FocusNote -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600
$p = Start-Process $exe -ArgumentList "--open-title", "九年级物理（北师版）" -PassThru
Start-Sleep -Seconds 13
if ($p.HasExited) { Write-Output ("APP EXITED " + $p.ExitCode); exit 1 }

$hwnd = $p.MainWindowHandle
if (-not $hwnd) { $hwnd = [W3]::FindWindowW($null, "焦点笔记") }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)

function FindByName([string]$name) {
  $c2 = [System.Windows.Automation.PropertyCondition]::new(
    [System.Windows.Automation.AutomationElement]::NameProperty, $name)
  return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c2)
}

Shot (Join-Path $OutDir "_tools_before.png") $hwnd

# 直尺：ToggleButton，用 TogglePattern 打开
$ruler = FindByName "直尺"
if (-not $ruler) { Write-Output "RULER BUTTON NOT FOUND" }
else {
  Write-Output ("ruler ctrl=" + $ruler.Current.ControlType.ProgrammaticName)
  $tp = $ruler.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
  $tp.Toggle()
  Start-Sleep -Milliseconds 1500
  Write-Output ("ruler toggled -> " + $tp.Current.ToggleState)
  Shot (Join-Path $OutDir "_tools_ruler.png") $hwnd
}

# 套索：RadioButton，Select 即可切换工具
$lasso = FindByName "套索"
if (-not $lasso) { Write-Output "LASSO BUTTON NOT FOUND" }
else {
  $lasso.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep -Milliseconds 1200
  Write-Output ("lasso selected=" + $lasso.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected)
  Shot (Join-Path $OutDir "_tools_lasso.png") $hwnd
}

if ($p.HasExited) { Write-Output "APP CRASHED" } else { Write-Output "APP ALIVE" }
Write-Output "DONE"
