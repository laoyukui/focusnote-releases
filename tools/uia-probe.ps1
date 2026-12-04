param(
  [string]$Out = "$env:TEMP\fn-shot.png",
  [string]$Filter = ""
)

# Offscreen probe: list UIA elements + PrintWindow capture. No input simulation.
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type @"
using System;
using System.Runtime.InteropServices;
public class W {
  [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
"@

[void][W]::SetProcessDpiAwareness(2)

$p = Get-Process FocusNote -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { Write-Output "NO_WINDOW"; exit 1 }

$h = $p.MainWindowHandle
Write-Output ("HWND=" + $h)

$r = New-Object W+RECT
[void][W]::GetWindowRect($h, [ref]$r)
$w = $r.R - $r.L; $hgt = $r.B - $r.T
Write-Output ("RECT=" + $r.L + "," + $r.T + " " + $w + "x" + $hgt)

$root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
$cond = [System.Windows.Automation.Condition]::TrueCondition
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
Write-Output ("UIA_COUNT=" + $all.Count)
foreach ($e in $all) {
  try {
    $ct = $e.Current.ControlType.ProgrammaticName
    $nm = $e.Current.Name
    $bb = $e.Current.BoundingRectangle
    if ($Filter -and $ct -notmatch $Filter) { continue }
    Write-Output ("ELEM|" + $ct + "|" + $nm + "|" + [int]$bb.X + "," + [int]$bb.Y + "," + [int]$bb.Width + "x" + [int]$bb.Height + "|" + $e.Current.IsEnabled)
  } catch {}
}

$bmp = New-Object System.Drawing.Bitmap($w, $hgt)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
[void][W]::PrintWindow($h, $hdc, 2)
$g.ReleaseHdc($hdc)
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
Write-Output ("SAVED=" + $Out)
