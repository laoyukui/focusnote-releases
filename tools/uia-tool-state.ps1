# Report which toolbar tool RadioButton is currently selected
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Get-Process FocusNote -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { Write-Output "NO_WINDOW"; exit 1 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)

$tools = @()
foreach ($e in $all) {
  if ($e.Current.ControlType.ProgrammaticName -eq "ControlType.RadioButton") {
    $bb = $e.Current.BoundingRectangle
    if ($bb.Y -gt 150 -and $bb.Y -lt 230 -and $bb.Width -eq 88) { $tools += $e }
  }
}
$tools = $tools | Sort-Object { $_.Current.BoundingRectangle.X }
$i = 0
foreach ($t in $tools) {
  $sel = $t.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
  Write-Output ("TOOL_" + $i + " x=" + [int]$t.Current.BoundingRectangle.X + " selected=" + $sel)
  $i++
}
