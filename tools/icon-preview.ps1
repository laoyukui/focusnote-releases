# 离屏把工具栏新图标按真实渲染参数画成 SVG 预览（Path 元素，20x20 网格，
# StrokeThickness 与 XAML 中一致），用于验证方向/形状/居中，不启动 app、不抓屏。
param(
  [string]$Out = "_icons_preview.svg"
)

# 与 MainWindow.xaml 中保持一致的数据
$calligraphy = "M6.7 15.2 V7.1 L13.2 4.7 V15.2 M6.7 15.2 H13.2 M6.7 10.1 H13.2"
$ballpoint   = "M7 8.4 L10 3.4 L13 8.4 M7 8.4 V13.7 M13 8.4 V13.7 M7 13.7 H13 M6.2 13.7 V16.6 M13.8 13.7 V16.6 M6.2 16.6 H13.8"
$wave        = "M2.4 10 C 4.8 4.9, 7.6 15.1, 10 10 S 15.2 4.9, 17.6 10"

$cell = 64          # 每个图标格子
$stroke = "#1E1B17"
$sel = "#EDECFD"

$sb = New-Object System.Text.StringBuilder
[void]$sb.Append('<svg xmlns="http://www.w3.org/2000/svg" width="' + ($cell * 9) + '" height="' + ($cell * 2 + 40) + '" viewBox="0 0 ' + ($cell * 9) + ' ' + ($cell * 2 + 40) + '">')
[void]$sb.Append('<rect width="100%" height="100%" fill="#F6F6F9"/>')
# 选中态背景块（模拟 RadioButton Checked 时的 EDECFD，38x44 DIP -> 等比放大）
$selW = 38 / 20 * $cell
$selH = 44 / 20 * $cell

function IconCell([int]$col, [int]$row, [string]$label, [string]$data, [double]$th, [bool]$checked) {
  $x = $col * $cell + 12
  $y = $row * ($cell + 20) + 10
  $cx = $x + $cell / 2
  $cy = $y + $cell / 2
  $s = ""
  if ($checked) {
    $s = '<rect x="' + ($cx - $selW / 2) + '" y="' + ($cy - $selH / 2) + '" width="' + $selW + '" height="' + $selH + '" rx="10" fill="' + $sel + '"/>'
  }
  # Path 20x20 缩放到 cell-16
  $scale = ($cell - 16) / 20.0
  $px = $cx - 10 * $scale
  $py = $cy - 10 * $scale
  $path = '<path d="' + $data + '" transform="translate(' + $px + ',' + $py + ') scale(' + $scale.ToString([System.Globalization.CultureInfo]::InvariantCulture) + ')" fill="none" stroke="' + $stroke + '" stroke-width="' + ($th / $scale).ToString([System.Globalization.CultureInfo]::InvariantCulture) + '" stroke-linecap="round" stroke-linejoin="round"/>'
  $lbl = '<text x="' + $cx + '" y="' + ($y + $cell + 14) + '" font-family="Segoe UI" font-size="13" fill="#5A5A66" text-anchor="middle">' + $label + '</text>'
  return $s + $path + $lbl
}

[void]$sb.Append((IconCell 1 0 "书法笔（选中）" $calligraphy 1.2 $true))
[void]$sb.Append((IconCell 2 0 "圆珠笔（选中）" $ballpoint 1.2 $true))
[void]$sb.Append((IconCell 4 0 "波浪·细（选中）" $wave 1.05 $true))
[void]$sb.Append((IconCell 5 0 "波浪·中（选中）" $wave 1.65 $true))
[void]$sb.Append((IconCell 6 0 "波浪·粗（选中）" $wave 2.4 $true))
[void]$sb.Append((IconCell 7 0 "书法笔（未选中）" $calligraphy 1.2 $false))
[void]$sb.Append('</svg>')

$bom = New-Object System.Text.UTF8Encoding($true)
[System.IO.File]::WriteAllText($Out, $sb.ToString(), $bom)
Write-Output ("OK -> " + (Resolve-Path $Out))
