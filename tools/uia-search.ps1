param([string]$Text = "")
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Get-Process FocusNote -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { Write-Output "NO_WINDOW"; exit 1 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)

# 找到搜索框（Edit 类型，名 搜索笔记）
# 搜索框 UIA 名称「搜索笔记」用码点拼，避免脚本编码问题
$searchName = [string][char]0x641C + [char]0x7D22 + [char]0x7B14 + [char]0x8BB0
$box = $null
foreach ($e in $all) {
  if ($e.Current.ControlType.ProgrammaticName -eq "ControlType.Edit" -and $e.Current.Name -eq $searchName) { $box = $e; break }
}
if (-not $box) { Write-Output "NO_SEARCHBOX"; exit 2 }

$vp = $box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
$vp.SetValue($Text)
Start-Sleep -Milliseconds 400
Write-Output ("SET_TEXT=" + $Text)

# 重新枚举，统计可见的笔记卡片（Group 类型，含标题）
$all2 = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
$groups = @()
foreach ($e in $all2) {
  if ($e.Current.ControlType.ProgrammaticName -eq "ControlType.Group") {
    $groups += $e.Current.Name
  }
}
Write-Output ("GROUPS=" + $groups.Count)
foreach ($g in $groups) { Write-Output ("CARD=" + $g) }
