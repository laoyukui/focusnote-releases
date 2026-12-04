param([double]$Value = 12)
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Get-Process FocusNote -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { Write-Output "NO_WINDOW"; exit 1 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)

# UIA 名称「粗细调节」用码点拼，避免脚本编码问题
$sliderName = [string][char]0x7C97 + [char]0x7EC6 + [char]0x8C03 + [char]0x8282
$slider = $null
foreach ($e in $all) {
  if ($e.Current.ControlType.ProgrammaticName -eq "ControlType.Slider" -and $e.Current.Name -eq $sliderName) { $slider = $e; break }
}
if (-not $slider) { Write-Output "NO_SLIDER"; exit 2 }

$rp = $slider.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
Write-Output ("BEFORE=" + $rp.Current.Value + " range=" + $rp.Current.Minimum + ".." + $rp.Current.Maximum)
$rp.SetValue($Value)
Start-Sleep -Milliseconds 400

# 重新读滑块值和微调行数值文本
$all2 = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
foreach ($e in $all2) {
  $ct = $e.Current.ControlType.ProgrammaticName
  if ($ct -eq "ControlType.Slider" -and $e.Current.Name -eq $sliderName) {
    Write-Output ("AFTER=" + $e.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern).Current.Value)
  }
  if ($ct -eq "ControlType.Text" -and $e.Current.Name -match "^\d+(\.\d)?$") {
    Write-Output ("TEXT=" + $e.Current.Name)
  }
}
