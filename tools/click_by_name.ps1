param(
    [Parameter(Mandatory = $true)][string]$Name,
    [int]$Times = 1,
    [int]$GapMs = 450
)

# 用真实鼠标消息点一个 UIA 元素。UIA 的 Invoke 不会产生 PointerPressed/Tapped，
# 测「点两次进入微调」这类手势必须走 SendInput。
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type @"
using System;
using System.Runtime.InteropServices;
public class NativeClick {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr extra);
}
"@

[NativeClick]::SetProcessDPIAware() | Out-Null

$proc = Get-Process -Name FocusNote -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $proc) { Write-Output "NO PROCESS"; exit 1 }

[NativeClick]::SetForegroundWindow($proc.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 250

$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
$cond = New-Object System.Windows.Automation.PropertyCondition(
    [System.Windows.Automation.AutomationElement]::NameProperty, $Name)

$el = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
if (-not $el) { Write-Output "NOT FOUND: $Name"; exit 2 }

$r = $el.Current.BoundingRectangle
$x = [int]($r.Left + $r.Width / 2)
$y = [int]($r.Top + $r.Height / 2)
Write-Output ("FOUND {0} rect=({1},{2},{3},{4}) click=({5},{6})" -f $Name, [int]$r.Left, [int]$r.Top, [int]$r.Width, [int]$r.Height, $x, $y)

for ($i = 0; $i -lt $Times; $i++) {
    [NativeClick]::SetCursorPos($x, $y) | Out-Null
    Start-Sleep -Milliseconds 90
    [NativeClick]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)   # left down
    Start-Sleep -Milliseconds 60
    [NativeClick]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)   # left up
    Write-Output ("CLICK {0}/{1}" -f ($i + 1), $Times)
    Start-Sleep -Milliseconds $GapMs
}
