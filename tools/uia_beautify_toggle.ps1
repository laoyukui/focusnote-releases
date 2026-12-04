# 字体美化图标（Button）的两段式交互自检：
#   第一次点 = 开启（图标亮起），第二次点 = 弹菜单
# 只用 UIA 的 InvokePattern，不模拟鼠标/键盘。
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Get-Process -Name FocusNote -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "NO PROCESS"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)

$btn = $null
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                     [System.Windows.Automation.Condition]::TrueCondition)
foreach ($e in $all) {
  if ($e.Current.Name -eq "自动美化") { $btn = $e; break }
}

if (-not $btn) { Write-Output "BEAUTIFY BUTTON NOT FOUND"; exit 1 }

Write-Output ("control type = " + $btn.Current.ControlType.ProgrammaticName)

$ip = $null
try {
  $ip = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
} catch {
  Write-Output "NO INVOKE PATTERN（还是 ToggleButton？）"
  exit 1
}

# 第一次：开启
$ip.Invoke()
Start-Sleep -Milliseconds 500
Write-Output "click1 = invoked (expect: icon lit, no menu)"

# 第二次：弹菜单
$ip.Invoke()
Start-Sleep -Milliseconds 700

# 菜单是独立顶层窗口，枚举桌面找 WinUI 的浮层窗口
$wins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
  [System.Windows.Automation.TreeScope]::Children,
  [System.Windows.Automation.Condition]::TrueCondition)

$popups = @()
foreach ($w in $wins) {
  if ($w.Current.ClassName -like "*WinUIDesktopWin32WindowClass*") { $popups += $w }
}

Write-Output ("popup windows = " + $popups.Count)

$texts = @()
foreach ($w in $popups) {
  $items = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                      [System.Windows.Automation.Condition]::TrueCondition)
  foreach ($i in $items) {
    if ($i.Current.Name) { $texts += $i.Current.Name }
  }
}

Write-Output ("menu texts = " + ($texts -join " / "))
