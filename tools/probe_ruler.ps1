param(
  [string]$Exe = "C:/Users/laoyu/WorkBuddy/焦点笔记/src/FocusNote/bin/Release/net9.0-windows10.0.19041.0/win-x64/FocusNote.exe",
  [int]$Wait = 9
)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$running = @(Get-Process -Name FocusNote -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
  Write-Output ("NOTE: already running pids = " + (($running | ForEach-Object { $_.Id }) -join ","))
}

Write-Output ("EXE " + (Get-Item $Exe).LastWriteTime)
$p = Start-Process -FilePath $Exe -ArgumentList "--open-first", "--ruler-probe" -PassThru
Start-Sleep -Seconds $Wait

$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition(
  [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $p.Id)
$win = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)

if ($win -eq $null) {
  Write-Output "NO WINDOW"
} else {
  Write-Output ("TITLE: " + $win.Current.Name)
  # 第二页的自检是延后一帧才写进标题的，再读一次
  Start-Sleep -Milliseconds 1200
  Write-Output ("TITLE2: " + $win.Current.Name)
}

Stop-Process -Id $p.Id -ErrorAction SilentlyContinue
