param(
    [string]$Exe = 'C:\Users\10998\Downloads\SNAP_Standalone\bin\SNAP Standalone.exe',
    [int]$WaitSeconds = 6
)
$ErrorActionPreference = 'Stop'
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public class Clicker {
  [DllImport("user32")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32")] public static extern bool EnumChildWindows(IntPtr p, EnumProc e, IntPtr l);
  [DllImport("user32")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32")] public static extern IntPtr PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32")] public static extern bool SetProcessDPIAware();
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}
"@
[void][Clicker]::SetProcessDPIAware()

$proc = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Seconds $WaitSeconds
if ($proc.HasExited) { Write-Output "app exited early"; exit 2 }
$pidTarget = $proc.Id
Write-Output "pid=$pidTarget"

$script:top = [IntPtr]::Zero
$script:juce = [IntPtr]::Zero
$cbTop = [Clicker+EnumProc]{
    param($h, $l)
    $p = [uint32]0
    [void][Clicker]::GetWindowThreadProcessId($h, [ref]$p)
    if ($p -eq $pidTarget) {
        $sb = New-Object System.Text.StringBuilder 256
        [void][Clicker]::GetClassName($h, $sb, 256)
        if ($sb.ToString() -like '*WindowsForms*' -or $sb.ToString() -like '*SNAP*') { $script:top = $h; return $false }
    }
    return $true
}
[void][Clicker]::EnumWindows($cbTop, [IntPtr]::Zero)
if ($script:top -ne [IntPtr]::Zero) {
    $cbChild = [Clicker+EnumProc]{
        param($h, $l)
        $sb = New-Object System.Text.StringBuilder 256
        [void][Clicker]::GetClassName($h, $sb, 256)
        $cls = $sb.ToString()
        $cr = New-Object Clicker+RECT; [void][Clicker]::GetClientRect($h, [ref]$cr)
        Write-Output ("  child class='{0}' client={1}x{2}" -f $cls, ($cr.Right-$cr.Left), ($cr.Bottom-$cr.Top))
        if ($cls -like 'JUCE*') { $script:juce = $h }
        return $true
    }
    [void][Clicker]::EnumChildWindows($script:top, $cbChild, [IntPtr]::Zero)
}

if ($script:juce -eq [IntPtr]::Zero) { Write-Output "NO JUCE CHILD WINDOW"; exit 3 }
Write-Output ("juce hwnd=0x{0:X}" -f $script:juce.ToInt64())

function Click-At([int]$x, [int]$y) {
    $lp = [IntPtr](($y -shl 16) -bor ($x -band 0xFFFF))
    [void][Clicker]::PostMessage($script:juce, 0x0200, [IntPtr]0, $lp)   # WM_MOUSEMOVE
    Start-Sleep -Milliseconds 80
    [void][Clicker]::PostMessage($script:juce, 0x0201, [IntPtr]1, $lp)   # WM_LBUTTONDOWN
    Start-Sleep -Milliseconds 60
    [void][Clicker]::PostMessage($script:juce, 0x0202, [IntPtr]0, $lp)   # WM_LBUTTONUP
    Start-Sleep -Milliseconds 200
}

# COMP footswitch is around (315, 597) in the 1034x659 editor; the DRIVE switch around (742, 597)
Write-Output "clicking COMP footswitch..."
Click-At 315 597
Write-Output "clicking DRIVE footswitch..."
Click-At 742 597
# a knob drag on the middle knob of the left pedal
Write-Output "dragging COMP knob..."
$lp = [IntPtr](((330 -shl 16) -bor 315))
[void][Clicker]::PostMessage($script:juce, 0x0200, [IntPtr]0, $lp)
Start-Sleep -Milliseconds 60
[void][Clicker]::PostMessage($script:juce, 0x0201, [IntPtr]1, $lp)
for ($i = 1; $i -le 10; $i++) {
    $lp2 = [IntPtr]((((330 - $i * 3) -shl 16) -bor 315))
    [void][Clicker]::PostMessage($script:juce, 0x0200, [IntPtr]1, $lp2)
    Start-Sleep -Milliseconds 40
}
[void][Clicker]::PostMessage($script:juce, 0x0202, [IntPtr]0, $lp)
Start-Sleep -Milliseconds 500

Write-Output "PID=$pidTarget"
