# 验证粗细交互链：启动 --open-first --width-tune 直接进微调模式，
# UIA RangeValue 设滑块值 -> 波浪线宽应实时联动；随后恢复 settings.json。
# 全程不碰鼠标、不抢焦点。必须单次调用跑完（子进程随调用结束被回收）。
param(
  [double]$SliderValue = 16,
  [string]$OutBar = "_app_bar2.png",
  [int]$WaitMs = 10000
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public class Win3 {
  [DllImport("shcore.dll")] public static extern bool SetProcessDpiAwareness(IntPtr v);
  [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
  [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
  [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr h, IntPtr o);
  [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
  [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr h);
  [DllImport("user32.dll")] public static extern int GetDpiForWindow(IntPtr h);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
'@
[Win3]::SetProcessDpiAwareness([IntPtr]2) | Out-Null

$exe = "C:\Users\laoyu\WorkBuddy\焦点笔记\src\FocusNote\bin\x64\Release\net9.0-windows10.0.19041.0\win-x64\FocusNote.exe"
$lib = Join-Path $env:LOCALAPPDATA "FocusNote\library"
$settings = Join-Path $lib "settings.json"
$bak = Join-Path $lib "settings.json._wtest_bak"

# 备份 settings.json
$restore = $false
if (Test-Path $settings) {
  Copy-Item $settings $bak -Force
  $restore = $true
  Write-Output ("backup -> " + $bak)
}

try {
  Get-Process FocusNote -ErrorAction SilentlyContinue | Stop-Process -Force
  Start-Sleep -Milliseconds 800
  $p = Start-Process $exe -ArgumentList "--open-first", "--width-tune" -PassThru
  Start-Sleep -Milliseconds $WaitMs
  if ($p.HasExited) { Write-Output ("APP EXITED code=" + $p.ExitCode); exit 1 }

  $root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)

  # 找滑块（粗细调节）
  $cond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Slider)
  $slider = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
  if ($slider -eq $null) { Write-Output "NO SLIDER"; exit 1 }
  Write-Output ("slider found: " + $slider.Current.AutomationId + " / " + $slider.Current.Name)

  $rvp = $slider.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
  Write-Output ("old value=" + $rvp.Current.Value)
  $rvp.SetValue($SliderValue)
  Start-Sleep -Milliseconds 800
  Write-Output ("new value=" + $rvp.Current.Value)

  # 点“完成”退出微调，让三条波浪重新显示（线宽应已按新档值更新）
  $btnCond = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, "完成粗细调节")
  $doneBtn = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $btnCond)
  if ($doneBtn -ne $null) {
    $doneBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 600
    Write-Output "done clicked"
  } else { Write-Output "NO DONE BUTTON" }

  # 截图（窗口 DC + PrintWindow 方法，实测有效）
  $hwnd = $p.MainWindowHandle
  $rc = New-Object Win3+RECT
  [Win3]::GetClientRect($hwnd, [ref]$rc) | Out-Null
  $w = $rc.R - $rc.L; $h = $rc.B - $rc.T
  $dpi = [Win3]::GetDpiForWindow($hwnd)
  $scale = $dpi / 96.0
  $hdc = [Win3]::GetDC($hwnd)
  $mem = [Win3]::CreateCompatibleDC($hdc)
  $bmp = [Win3]::CreateCompatibleBitmap($hdc, $w, $h)
  [Win3]::SelectObject($mem, $bmp) | Out-Null
  [Win3]::PrintWindow($hwnd, $mem, 2) | Out-Null
  $img = [System.Drawing.Image]::FromHbitmap($bmp)
  $y0 = [int](40 * $scale)
  $y1 = [int]((40 + 56) * $scale)
  $bh = $y1 - $y0
  $bar = New-Object System.Drawing.Bitmap($w, $bh)
  $gfx = [System.Drawing.Graphics]::FromImage($bar)
  $dstRect = New-Object System.Drawing.Rectangle(0, 0, $w, $bh)
  $srcRect = New-Object System.Drawing.Rectangle(0, $y0, $w, $y1)
  $gfx.DrawImage($img, $dstRect, $srcRect, [System.Drawing.GraphicsUnit]::Pixel)
  $savePath = $OutBar
  if (-not [System.IO.Path]::IsPathRooted($savePath)) { $savePath = Join-Path (Get-Location) $OutBar }
  $bar.Save($savePath)
  Write-Output ("bar -> " + $savePath)
  $gfx.Dispose(); $bar.Dispose(); $img.Dispose()
  [Win3]::DeleteObject($bmp) | Out-Null
  [Win3]::DeleteDC($mem) | Out-Null
  [Win3]::ReleaseDC($hwnd, $hdc) | Out-Null
}
finally {
  Get-Process FocusNote -ErrorAction SilentlyContinue | Stop-Process -Force
  if ($restore -and (Test-Path $bak)) {
    Copy-Item $bak $settings -Force
    Remove-Item $bak -Force
    Write-Output "settings.json restored"
  }
}
