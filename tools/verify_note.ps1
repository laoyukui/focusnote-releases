# 笔记会话验证：预览按钮应隐藏；顺带确认工具栏布局完整。
param([string]$Title = "八年级（笔记）", [string]$OutDir = "C:\Users\laoyu\WorkBuddy\焦点笔记\tools")

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$exe = "C:\Users\laoyu\WorkBuddy\焦点笔记\src\FocusNote\bin\x64\Release\net9.0-windows10.0.19041.0\win-x64\FocusNote.exe"
Stop-Process -Name FocusNote -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800
$p = Start-Process $exe -ArgumentList "--open-title", $Title -PassThru
Start-Sleep -Seconds 9
if ($p.HasExited) { Write-Output ("EXITED code=" + $p.ExitCode); exit 1 }
$hwnd = $p.MainWindowHandle
if (-not $hwnd) { $hwnd = (Get-Process -Id $p.Id).MainWindowHandle }
if (-not $hwnd) { Write-Output "NO WINDOW"; exit 2 }
Write-Output ("hwnd=" + $hwnd)

$root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
$cond = [System.Windows.Automation.PropertyCondition]::new(
  [System.Windows.Automation.AutomationElementIdentifiers]::ControlTypeProperty,
  [System.Windows.Automation.ControlType]::Button)
$buttons = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
$names = @()
foreach ($b in $buttons) { if ($b.Current.Name) { $names += $b.Current.Name } }
Write-Output ("buttons: " + ($names -join " | "))
$hasThumb = $false
foreach ($b in $buttons) { if ($b.Current.Name -eq "页面预览") { $hasThumb = $true } }
Write-Output ("thumb button in note session: " + $hasThumb + " (expect False)")
Write-Output "DONE"
