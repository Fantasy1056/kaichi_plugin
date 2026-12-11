param(
    [string]$Exe = 'C:\Users\10998\Downloads\SNAP_Standalone\bin\SNAP Standalone.exe',
    [string]$OutPng = 'C:\Users\10998\Downloads\SNAP_Standalone\bin\screenshot.png',
    [int]$WaitSeconds = 7,
    [switch]$Reuse
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public class WinCap {
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32")] public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32")] public static extern IntPtr GetDesktopWindow();
    [DllImport("user32")] public static extern bool SetProcessDPIAware();
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@

[void][WinCap]::SetProcessDPIAware()
$HWND_TOPMOST = [IntPtr](-1)
$SWP_SHOWWINDOW = 0x40
$SWP_NOSIZE = 0x1
$SWP_NOMOVE = 0x2

if (-not $Reuse) {
    $proc = Start-Process -FilePath $Exe -PassThru
    Write-Output "started pid=$($proc.Id)"
    Start-Sleep -Seconds $WaitSeconds
    if ($proc.HasExited) { Write-Output "PROCESS EXITED early code=$($proc.ExitCode)"; exit 2 }
} else {
    $proc = Get-Process -Name 'SNAP Standalone' -ErrorAction Stop | Select-Object -First 1
    Write-Output "reuse pid=$($proc.Id)"
    Start-Sleep -Seconds 1
}

$targetPid = $proc.Id
$script:found = [IntPtr]::Zero
$cb = [WinCap+EnumProc]{
    param($h, $l)
    $p = [uint32]0
    [void][WinCap]::GetWindowThreadProcessId($h, [ref]$p)
    if ($p -eq $targetPid -and [WinCap]::IsWindowVisible($h)) {
        $sb = New-Object System.Text.StringBuilder 512
        [void][WinCap]::GetWindowText($h, $sb, 512)
        $t = $sb.ToString()
        if ($t.Length -gt 0) {
            $script:found = $h
            $script:title = $t
            return $false
        }
    }
    return $true
}
[void][WinCap]::EnumWindows($cb, [IntPtr]::Zero)

if ($script:found -eq [IntPtr]::Zero) { Write-Output "NO WINDOW FOUND"; exit 3 }
$hwnd = $script:found
Write-Output ("window hwnd=0x{0:X} title='{1}'" -f $hwnd.ToInt64(), $script:title)

$r = New-Object WinCap+RECT
[void][WinCap]::GetWindowRect($hwnd, [ref]$r)
$w = $r.Right - $r.Left
$h2 = $r.Bottom - $r.Top
Write-Output "rect=$($r.Left),$($r.Top) ${w}x${h2}"

[void][WinCap]::ShowWindow($hwnd, 5)
[void][WinCap]::SetWindowPos($hwnd, $HWND_TOPMOST, 0, 0, 0, 0, $SWP_NOSIZE -bor $SWP_NOMOVE -bor $SWP_SHOWWINDOW)
[void][WinCap]::SetForegroundWindow($hwnd)
Start-Sleep -Milliseconds 1200

[void][WinCap]::GetWindowRect($hwnd, [ref]$r)
$w = $r.Right - $r.Left; $h2 = $r.Bottom - $r.Top

# 1) PrintWindow with PW_RENDERFULLCONTENT
$bmp = New-Object System.Drawing.Bitmap $w, $h2
$g = [System.Drawing.Graphics]::FromImage($bmp)
$hdc = $g.GetHdc()
$ok = [WinCap]::PrintWindow($hwnd, $hdc, 2)
$g.ReleaseHdc($hdc)
$g.Dispose()
Write-Output "PrintWindow=$ok"

# check whether the image is entirely black
$samples = 0; $nonzero = 0
for ($y = 5; $y -lt $h2; $y += 17) {
    for ($x = 5; $x -lt $w; $x += 17) {
        $c = $bmp.GetPixel($x, $y)
        $samples++
        if ($c.R -gt 6 -or $c.G -gt 6 -or $c.B -gt 6) { $nonzero++ }
    }
}
Write-Output "PrintWindow non-black samples: $nonzero / $samples"

if ($nonzero -lt ($samples / 20)) {
    Write-Output "falling back to screen capture"
    $bmp.Dispose()
    $bmp = New-Object System.Drawing.Bitmap $w, $h2
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($r.Left, $r.Top, 0, 0, (New-Object System.Drawing.Size $w, $h2))
    $g.Dispose()
}

$bmp.Save($OutPng, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "saved $OutPng"
Write-Output "PID=$targetPid"



