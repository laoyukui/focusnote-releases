param(
    [Parameter(Mandatory = $true)][string]$Name,
    [int]$DeltaX = -60,
    [int]$Steps = 8
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type @"
using System;
using System.Runtime.InteropServices;
public class NativeDrag {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr extra);
}
"@

[NativeDrag]::SetProcessDPIAware() | Out-Null

$proc = Get-Process -Name FocusNote -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $proc) { Write-Output "NO PROCESS"; exit 1 }

[NativeDrag]::SetForegroundWindow($proc.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 250

$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::NameProperty, $Name)

$el = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
if (-not $el) { Write-Output "NOT FOUND: $Name"; exit 2 }

$r = $el.Current.BoundingRectangle
$startX = [int]($r.Left + $r.Width / 2)
$y = [int]($r.Top + $r.Height / 2)
Write-Output ("FOUND {0} rect=({1},{2},{3},{4}) start=({5},{6})" -f $Name, [int]$r.Left, [int]$r.Top, [int]$r.Width, [int]$r.Height, $startX, $y)

[NativeDrag]::SetCursorPos($startX, $y) | Out-Null
Start-Sleep -Milliseconds 120
[NativeDrag]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
Start-Sleep -Milliseconds 120

for ($i = 1; $i -le $Steps; $i++) {
    $x = [int]($startX + $DeltaX * $i / $Steps)
    [NativeDrag]::SetCursorPos($x, $y) | Out-Null
    Start-Sleep -Milliseconds 45
}

Start-Sleep -Milliseconds 120
[NativeDrag]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
Write-Output ("DRAG {0} -> {1}" -f $startX, ($startX + $DeltaX))
