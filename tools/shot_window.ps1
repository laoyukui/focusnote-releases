# Capture the running FocusNote window to a PNG (PrintWindow, no input simulation).
param(
  [string]$Out = "C:/Users/laoyu/WorkBuddy/焦点笔记/tools/_beautify.png"
)

Add-Type -AssemblyName System.Drawing

Add-Type @'
using System;
using System.Runtime.InteropServices;
public class W5 {
  [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
  [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
  [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
  [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint s, uint l, byte[] buf, ref BIH bi, uint u);
  [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
  [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
  [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct BIH {
    public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
    public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
    public uint biClrUsed; public uint biClrImportant; }
}
'@

[W5]::SetProcessDpiAwareness(2) | Out-Null

$p = Get-Process -Name FocusNote -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "NO PROCESS"; exit 1 }

$hwnd = $p.MainWindowHandle
if (-not $hwnd -or $hwnd -eq [IntPtr]::Zero) { Write-Output "NO HWND"; exit 1 }

$rc = New-Object W5+RECT
[W5]::GetClientRect($hwnd, [ref]$rc) | Out-Null
$w = $rc.R - $rc.L; $h = $rc.B - $rc.T
if ($w -le 0 -or $h -le 0) { Write-Output "EMPTY CLIENT"; exit 1 }

$hdc = [W5]::GetDC($hwnd)
$mem = [W5]::CreateCompatibleDC($hdc)
$bmp = [W5]::CreateCompatibleBitmap($hdc, $w, $h)
[W5]::SelectObject($mem, $bmp) | Out-Null
[W5]::PrintWindow($hwnd, $mem, 2) | Out-Null

$bi = New-Object W5+BIH
$bi.biSize = 40; $bi.biWidth = $w; $bi.biHeight = -$h; $bi.biPlanes = 1; $bi.biBitCount = 32
$buf = New-Object byte[] ($w * $h * 4)
[W5]::GetDIBits($mem, $bmp, 0, [System.UInt32]$h, $buf, [ref]$bi, 0) | Out-Null

$shot = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$data = $shot.LockBits((New-Object System.Drawing.Rectangle(0,0,$w,$h)), [System.Drawing.Imaging.ImageLockMode]::WriteOnly, $shot.PixelFormat)
[System.Runtime.InteropServices.Marshal]::Copy($buf, 0, $data.Scan0, $buf.Length)
$shot.UnlockBits($data)
$shot.Save($Out)

[W5]::DeleteObject($bmp) | Out-Null
[W5]::DeleteDC($mem) | Out-Null
[W5]::ReleaseDC($hwnd, $hdc) | Out-Null

$shot.Dispose()
Write-Output ("shot " + $w + "x" + $h + " -> " + $Out)
