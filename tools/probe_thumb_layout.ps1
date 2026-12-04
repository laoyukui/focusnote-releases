# 诊断：缩略图网格的实际布局几何（宽度 / 左侧留白 / 单元格间距）。
# 只读 UIA + PrintWindow，不模拟鼠标。
param(
  [string]$Title = "九年级物理（北师版）",
  [string]$OutDir = "C:/Users/laoyu/WorkBuddy/焦点笔记/tools"
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing

Add-Type @'
using System;
using System.Runtime.InteropServices;
public class W2 {
  [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string n);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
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

[W2]::SetProcessDpiAwareness(2) | Out-Null

function Shot([string]$Out, [IntPtr]$Hwnd) {
  $rc = New-Object W2+RECT
  [W2]::GetClientRect($Hwnd, [ref]$rc) | Out-Null
  $w = $rc.R - $rc.L; $h = $rc.B - $rc.T
  $hdc = [W2]::GetDC($Hwnd)
  $mem = [W2]::CreateCompatibleDC($hdc)
  $bmp = [W2]::CreateCompatibleBitmap($hdc, $w, $h)
  [W2]::SelectObject($mem, $bmp) | Out-Null
  [W2]::PrintWindow($Hwnd, $mem, 2) | Out-Null
  $bi = New-Object W2+BIH
  $bi.biSize = 40; $bi.biWidth = $w; $bi.biHeight = -$h; $bi.biPlanes = 1; $bi.biBitCount = 32
  $buf = New-Object byte[] ($w * $h * 4)
  [W2]::GetDIBits($mem, $bmp, 0, [System.UInt32]$h, $buf, [ref]$bi, 0) | Out-Null
  $shot = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $data = $shot.LockBits((New-Object System.Drawing.Rectangle(0,0,$w,$h)), [System.Drawing.Imaging.ImageLockMode]::WriteOnly, $shot.PixelFormat)
  [System.Runtime.InteropServices.Marshal]::Copy($buf, 0, $data.Scan0, $buf.Length)
  $shot.UnlockBits($data)
  $shot.Save($Out)
  $shot.Dispose()
  [W2]::DeleteObject($bmp) | Out-Null
  [W2]::DeleteDC($mem) | Out-Null
  [W2]::ReleaseDC($Hwnd, $hdc) | Out-Null
  Write-Output ("shot %dx%d -> %s" -f $w, $h, $Out)
}

$exe = "C:/Users/laoyu/WorkBuddy/焦点笔记/src/FocusNote/bin/Release/net9.0-windows10.0.19041.0/win-x64/FocusNote.exe"
Stop-Process -Name FocusNote -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 600
$p = Start-Process $exe -ArgumentList "--open-title", $Title -PassThru
Start-Sleep -Seconds 14
if ($p.HasExited) { Write-Output ("APP EXITED " + $p.ExitCode); exit 1 }

$hwnd = $p.MainWindowHandle
if (-not $hwnd) { $hwnd = [W2]::FindWindowW($null, "焦点笔记") }
$dpi = [W2]::GetDpiForWindow($hwnd)
Write-Output ("hwnd=" + $hwnd + " dpi=" + $dpi + " scale=" + ($dpi / 96.0))

$root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
$wr = $root.Current.BoundingRectangle
Write-Output ("window rect: L=" + $wr.Left + " T=" + $wr.Top + " W=" + $wr.Width + " H=" + $wr.Height)

$bcond = [System.Windows.Automation.PropertyCondition]::new(
  [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
  [System.Windows.Automation.ControlType]::Button)
$buttons = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $bcond)
foreach ($b in $buttons) {
  if ($b.Current.Name -eq "页面预览") {
    $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    break
  }
}
Start-Sleep -Seconds 5

$idcond = [System.Windows.Automation.PropertyCondition]::new(
  [System.Windows.Automation.AutomationElement]::AutomationIdProperty, "ThumbGrid")
$grid = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $idcond)
if ($grid) {
  $gr = $grid.Current.BoundingRectangle
  Write-Output ("ThumbGrid: L=" + $gr.Left + " T=" + $gr.Top + " W=" + $gr.Width + " H=" + $gr.Height + " class=" + $grid.Current.ClassName)
} else {
  Write-Output "ThumbGrid NOT FOUND (AutomationId)"
}

$lcond = [System.Windows.Automation.PropertyCondition]::new(
  [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
  [System.Windows.Automation.ControlType]::ListItem)
$items = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $lcond)
Write-Output ("items=" + $items.Count)
$n = 0
foreach ($it in $items) {
  $r = $it.Current.BoundingRectangle
  if ([double]::IsInfinity($r.Left)) { continue }
  if ($r.Width -le 0) { continue }
  Write-Output ("  item " + $it.Current.Name + " L=" + [math]::Round($r.Left,1) + " T=" + [math]::Round($r.Top,1) + " W=" + [math]::Round($r.Width,1) + " H=" + [math]::Round($r.Height,1))
  $n++
  if ($n -ge 12) { break }
}

Shot (Join-Path $OutDir "_probe_thumbs.png") $hwnd
Write-Output "DONE"
