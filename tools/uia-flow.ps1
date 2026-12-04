# 一次性流程：启动 FocusNote（--open-first 进编辑页）→ 等窗口就绪 → 离屏截图。
# 不抢焦点、不模拟鼠标。整条流程必须在同一次 PowerShell 调用里跑完：
# 子进程会随调用结束被回收，拆开跑 app 就驻留不了。
param(
  [string]$OutFull = "_shot_full.png",
  [string]$OutBar = "_shot_toolbar.png",
  [int]$WaitMs = 9000
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public class Win2 {
  [DllImport("shcore.dll")] public static extern bool SetProcessDpiAwareness(IntPtr v);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
  [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr h, IntPtr o);
  [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
  [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr h);
  [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr d, int dx, int dy, int w, int h, IntPtr s, int sx, int sy, uint r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
'@
# 显式设 DPI unaware：GetClientRect 才会返回逻辑尺寸，PrintWindow 把内容缩放填满
# 逻辑位图（实测有效；PerMonitorAware 下物理尺寸位图抓到的是全黑）。
[Win2]::SetProcessDpiAwareness([IntPtr]0) | Out-Null

function Save-Region {
  param([IntPtr]$Hwnd, [int]$SX, [int]$SY, [int]$DW, [int]$DH, [string]$Path)
  $rc = New-Object Win2+RECT
  [Win2]::GetClientRect($Hwnd, [ref]$rc) | Out-Null
  $cw = $rc.R - $rc.L; $ch = $rc.B - $rc.T
  $src = [Win2]::CreateCompatibleDC([IntPtr]0)
  $bmp = [Win2]::CreateCompatibleBitmap($src, $cw, $ch)
  $hold = [Win2]::SelectObject($src, $bmp)
  [Win2]::PrintWindow($Hwnd, $src, 2) | Out-Null
  $dst = [Win2]::CreateCompatibleDC([IntPtr]0)
  $bmp2 = [Win2]::CreateCompatibleBitmap($dst, $DW, $DH)
  $hold2 = [Win2]::SelectObject($dst, $bmp2)
  [Win2]::BitBlt($dst, 0, 0, $DW, $DH, $src, $SX, $SY, 0xC000CA) | Out-Null
  [Win2]::SelectObject($src, $hold) | Out-Null
  $img = [System.Drawing.Bitmap]::FromHbitmap($bmp2)
  $img.Save($Path)
  $img.Dispose()
  [Win2]::SelectObject($dst, $hold2) | Out-Null
  [Win2]::DeleteObject($bmp) | Out-Null
  [Win2]::DeleteObject($bmp2) | Out-Null
  [Win2]::DeleteDC($src) | Out-Null
  [Win2]::DeleteDC($dst) | Out-Null
  Write-Output ("OK " + $DW + "x" + $DH + " -> " + $Path)
}

$exe = "C:\Users\laoyu\WorkBuddy\焦点笔记\src\FocusNote\bin\x64\Release\net9.0-windows10.0.19041.0\win-x64\FocusNote.exe"
Get-Process FocusNote -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800
$p = Start-Process $exe -ArgumentList "--open-first" -PassThru
Start-Sleep -Milliseconds $WaitMs
if ($p.HasExited) { Write-Output ("APP EXITED code=" + $p.ExitCode); exit 1 }

$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$rc = New-Object Win2+RECT
[Win2]::GetClientRect($p.MainWindowHandle, [ref]$rc) | Out-Null
$cw = $rc.R - $rc.L
Write-Output ("client " + $cw + "x" + ($rc.B - $rc.T))
Write-Output ("IsOffscreen=" + $root.Current.IsOffscreen)

# UIA 触发一次工具切换，逼窗口重绘一帧（PrintWindow 对没有合成帧的后台窗口只能抓到黑）
$cond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::RadioButton)
$radios = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
$list = @()
foreach ($r in $radios) {
  $bb = $r.Current.BoundingRectangle
  $list += ($r.Current.Name + " | x=" + [int]$bb.X + " y=" + [int]$bb.Y + " w=" + [int]$bb.Width + " h=" + [int]$bb.Height)
}
$list | ForEach-Object { Write-Output ("RB: " + $_) }
# 工具栏在 y≈92 屏幕区（200% DPI 下 44x44 按钮），按 x 排序，index 1 = 书法笔
$toolbar = @()
foreach ($r in $radios) {
  $bb = $r.Current.BoundingRectangle
  if ($bb.Width -eq 44 -and $bb.Height -eq 44 -and $bb.Y -ge 80 -and $bb.Y -le 110) { $toolbar += $r }
}
$toolbar = $toolbar | Sort-Object { $_.Current.BoundingRectangle.X }
Write-Output ("toolbar radios=" + @($toolbar).Count)
if (@($toolbar).Count -ge 2) {
  try {
    $toolbar[1].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Write-Output ("UIA select toolbar[1] x=" + [int]$toolbar[1].Current.BoundingRectangle.X)
  } catch { Write-Output ("select failed: " + $_.Exception.Message) }
}
Start-Sleep -Milliseconds 1500

Save-Region -Hwnd $p.MainWindowHandle -SX 0 -SY 0 -DW $cw -DH ($rc.B - $rc.T) -Path $OutFull
# 工具栏在第 40 DIP 起（标签栏 40 高）
Save-Region -Hwnd $p.MainWindowHandle -SX 0 -SY 40 -DW $cw -DH 56 -Path $OutBar
