param([int]$Index = 1)
# Select toolbar tool by position (0=pen 1=calligraphy 2=ballpoint 3=highlighter 4=eraser 5=laser)
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Get-Process FocusNote -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { Write-Output "NO_WINDOW"; exit 1 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)

# toolbar RadioButtons: y around 184, width 88
$tools = @()
foreach ($e in $all) {
  if ($e.Current.ControlType.ProgrammaticName -eq "ControlType.RadioButton") {
    $bb = $e.Current.BoundingRectangle
    if ($bb.Y -gt 150 -and $bb.Y -lt 230 -and $bb.Width -eq 88) {
      $tools += $e
    }
  }
}
$tools = $tools | Sort-Object { $_.Current.BoundingRectangle.X }
Write-Output ("TOOLS=" + $tools.Count)
if ($Index -ge $tools.Count) { Write-Output "BAD_INDEX"; exit 2 }
$tools[$Index].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
Start-Sleep -Milliseconds 300
Write-Output ("SELECTED_" + $Index)
