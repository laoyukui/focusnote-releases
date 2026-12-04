# Beauty-icon interaction probe (UIA only, no input simulation).
# All Chinese strings are matched via UTF-8 Base64 so this file stays pure ASCII
# (PowerShell 5.1 reads BOM-less files as ANSI and would garble them).
$B_MAIN        = "6Ieq5Yqo576O5YyW"          # auto-beautify button name
$B_TOGGLE_HEAD = "6Ieq5Yqo576O5YyWIMK3"      # menu toggle item prefix
$B_RESTORE     = "6L+Y5Y6f5Li65omL5YaZ"      # restore-to-handwriting item

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function B64($s) {
  if (-not $s) { return "" }
  return [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($s))
}

$p = Get-Process -Name FocusNote -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "NO PROCESS"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$ANY = [System.Windows.Automation.Condition]::TrueCondition

# WinUI 3 的 Flyout 挂主窗口的 UIA 树里（不是独立 HWND），所以直接在主窗口子树里找 MenuItem
function Get-MenuItems {
  $out = @()
  $items = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $ANY)
  foreach ($i in $items) {
    if ($i.Current.ControlType -eq [System.Windows.Automation.ControlType]::MenuItem) {
      $out += $i
    }
  }
  return $out
}

function Test-MenuOpen {
  return ((Get-MenuItems).Count -gt 0)
}

# locate the beauty button on the toolbar
$btn = $null
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $ANY)
foreach ($e in $all) {
  if ((B64 $e.Current.Name) -eq $B_MAIN) { $btn = $e; break }
}
if (-not $btn) { Write-Output "BUTTON NOT FOUND"; exit 1 }

$ip = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)

# step1: click once. If beautify is already ON this must open the menu.
$ip.Invoke()
Start-Sleep -Milliseconds 800
$menu = Get-MenuItems
Write-Output ("step1 menu = " + ($menu.Count -gt 0))

if ($menu.Count -gt 0) {
  $toggle = $null
  $restore = $null
  foreach ($e in $menu) {
    $n = B64 $e.Current.Name
    if (-not $toggle -and $n.StartsWith($B_TOGGLE_HEAD)) { $toggle = $e }
    if (-not $restore -and $n -eq $B_RESTORE) { $restore = $e }
  }
  $re = "n/a"
  if ($restore) { $re = $restore.Current.IsEnabled }
  Write-Output ("step1 menuItems = " + $menu.Count + " toggle = " + ($toggle -ne $null) +
                " restore = " + ($restore -ne $null) + " restoreEnabled = " + $re)

  if ($toggle) {
    $tp = $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    Write-Output ("step2 toggleState = " + $tp.Current.ToggleState)
    $tp.Toggle()
    Start-Sleep -Milliseconds 700
    Write-Output ("step2 menuAfterToggle = " + (Test-MenuOpen))
  } else {
    Write-Output "step2 toggle NOT FOUND"
  }
}

# step3: beautify should be OFF now; one click = turn on only, no menu
$ip.Invoke()
Start-Sleep -Milliseconds 800
Write-Output ("step3 menu = " + (Test-MenuOpen))

$log = Join-Path $env:LOCALAPPDATA "FocusNote\ink.log"
$tail = Get-Content $log -Tail 60 | Where-Object { $_ -match "BEAUTIFY (on|off)" }
Write-Output ("log = " + ($tail -join " | "))
