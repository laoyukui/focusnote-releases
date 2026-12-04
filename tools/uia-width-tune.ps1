param([int]$Plus = 0, [int]$Minus = 0, [switch]$Done)
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$p = Get-Process FocusNote -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { Write-Output "NO_WINDOW"; exit 1 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$cond = [System.Windows.Automation.Condition]::TrueCondition
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
foreach ($e in $all) {
  $nm = $e.Current.Name
  if ($Done -and $nm -eq ([string][char]0x5B8C + [char]0x6210 + [char]0x7C97 + [char]0x7EC6 + [char]0x8C03 + [char]0x8282)) {
    $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Write-Output "INVOKED_DONE"
  }
  if ($nm -eq "调粗" -and $Plus -gt 0) {
    for ($i = 0; $i -lt $Plus; $i++) { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 150 }
    Write-Output "INVOKED_PLUS x$Plus"
  }
  if ($nm -eq "调细" -and $Minus -gt 0) {
    for ($i = 0; $i -lt $Minus; $i++) { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 150 }
    Write-Output "INVOKED_MINUS x$Minus"
  }
}
# 读微调行数值（调细/调粗之间的 Text 元素）
foreach ($e in $all) {
  if ($e.Current.ControlType.ProgrammaticName -eq "ControlType.Text" -and $e.Current.Name -match "^\d+(\.\d)?$") {
    Write-Output ("VALUE=" + $e.Current.Name)
  }
}
