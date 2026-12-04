# List toolbar buttons/toggles and their UIA names (diagnostics only).
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Get-Process -Name FocusNote -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "NO PROCESS"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                     [System.Windows.Automation.Condition]::TrueCondition)
Write-Output ("count=" + $all.Count)

foreach ($e in $all) {
  $ct = $e.Current.ControlType.ProgrammaticName
  if ($ct -match "Button|Radio") {
    $n = $e.Current.Name
    if ($n) { Write-Output ($ct + " | " + $n) }
  }
}
