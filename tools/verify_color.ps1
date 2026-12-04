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


$exe = "C:/Users/laoyu/WorkBuddy/焦点笔记/发布/焦点笔记/FocusNote.exe"
Stop-Process -Name FocusNote -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600
$p = Start-Process $exe -ArgumentList "--open-title", "九年级物理（北师版）" -PassThru
Start-Sleep -Seconds 13
if ($p.HasExited) { Write-Output ("APP EXITED " + $p.ExitCode); exit 1 }

$hwnd = $p.MainWindowHandle
if (-not $hwnd) { $hwnd = [W3]::FindWindowW($null, "焦点笔记") }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)

function Texts() {
  $cond = [System.Windows.Automation.PropertyCondition]::new(
    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
    [System.Windows.Automation.ControlType]::Text)
  $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
  $out = @()
  foreach ($t in $all) { if ($t.Current.Name) { $out += $t.Current.Name } }
  return $out
}

function FindColor([string]$name) {
  $c1 = [System.Windows.Automation.PropertyCondition]::new(
    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
    [System.Windows.Automation.ControlType]::RadioButton)
  $c2 = [System.Windows.Automation.PropertyCondition]::new(
    [System.Windows.Automation.AutomationElement]::NameProperty, $name)
  $both = [System.Windows.Automation.AndCondition]::new($c1, $c2)
  return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $both)
}

Shot (Join-Path $OutDir "_color_before.png") $hwnd
$txt = Texts
Write-Output ("BEFORE texts: " + ($txt -join " | "))

$dot = FindColor "朱红"
if (-not $dot) { Write-Output "朱红 NOT FOUND"; }
else {
  Write-Output ("朱红 found, selected=" + $dot.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected)
  $dot.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep -Milliseconds 1200
  Shot (Join-Path $OutDir "_color_red.png") $hwnd
  $txt = Texts
  $pop = ($txt | Where-Object { $_ -match "换成这个颜色" })
  Write-Output ("AFTER red: popup=" + [string]::IsNullOrEmpty($pop) + " texts=" + ($txt -join " | "))
}

$dot2 = FindColor "靛蓝"
if ($dot2) {
  $dot2.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep -Milliseconds 1000
  Shot (Join-Path $OutDir "_color_blue.png") $hwnd
  Write-Output ("AFTER blue selected=" + $dot2.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected)
}

if ($p.HasExited) { Write-Output "APP CRASHED" } else { Write-Output "APP ALIVE" }
Write-Output "DONE"
