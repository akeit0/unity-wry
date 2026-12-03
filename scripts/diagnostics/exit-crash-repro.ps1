# Reproduces the Unity 6.6 Windows player crash on exit (see README > Known issues).
# Launches a player windowed, optionally opens the demo's color picker, then exits the chosen way,
# and reports the exit code. 0xC0000005 / 0xC000041D (-1073741819 / -1073740771) mean it crashed.
#
#   pwsh scripts/diagnostics/exit-crash-repro.ps1 -Runs 6 -Exit xbutton
#   pwsh scripts/diagnostics/exit-crash-repro.ps1 -Runs 6 -Exit xbutton -NoPicker -Exe <player without WebView>
#
# -Exit:    xbutton (click the title-bar X) | close (posted WM_CLOSE) | altf4 | hoverclose (hover X, then WM_CLOSE)
# -Dismiss: escape | click (click the 3D scene) — how the color picker is closed
param(
    [int]$Runs = 3,
    [ValidateSet("xbutton", "close", "altf4", "hoverclose")][string]$Exit = "xbutton",
    [ValidateSet("escape", "click")][string]$Dismiss = "click",
    [switch]$NoPicker,
    [string]$Exe = (Join-Path $PSScriptRoot "../../UnityWRY/Build/Windows/UnityWRY.exe"),
    [string]$ExtraArgs = ""
)
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class ReproWin {
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref POINT p);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint f, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
}
'@
function Click($x, $y) {
    [ReproWin]::SetCursorPos($x, $y) | Out-Null; Start-Sleep -Milliseconds 200
    [ReproWin]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 60
    [ReproWin]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
}
function Key($vk) { [ReproWin]::keybd_event($vk, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 40; [ReproWin]::keybd_event($vk, 0, 2, [UIntPtr]::Zero) }

$Exe = (Resolve-Path $Exe).Path
foreach ($run in 1..$Runs) {
    $p = Start-Process $Exe -ArgumentList "-screen-width 1280 -screen-height 720 -screen-fullscreen 0 $ExtraArgs" -PassThru
    Start-Sleep 8
    $h = $p.MainWindowHandle
    [ReproWin]::SetForegroundWindow($h) | Out-Null; Start-Sleep -Milliseconds 300
    $c = New-Object ReproWin+RECT; [ReproWin]::GetClientRect($h, [ref]$c) | Out-Null
    $o = New-Object ReproWin+POINT; [ReproWin]::ClientToScreen($h, [ref]$o) | Out-Null
    $w = New-Object ReproWin+RECT; [ReproWin]::GetWindowRect($h, [ref]$w) | Out-Null

    if (-not $NoPicker) {
        # Demo panel: custom color input, right of the five swatches (Normalized rect starts at x 0.66, y 0.03).
        Click ($o.X + [int]($c.R * 0.66) + 238) ($o.Y + [int]($c.B * 0.03) + 307)
        Start-Sleep 2
        if ($Dismiss -eq "click") { Click ($o.X + 300) ($o.Y + 600) } else { Key 0x1B }
        Start-Sleep 1
    }

    switch ($Exit) {
        "xbutton" { Click ($w.R - 23) ($w.T + 15) }
        "altf4" { [ReproWin]::keybd_event(0x12, 0, 0, [UIntPtr]::Zero); Key 0x73; [ReproWin]::keybd_event(0x12, 0, 2, [UIntPtr]::Zero) }
        "hoverclose" { [ReproWin]::SetCursorPos($w.R - 23, $w.T + 15) | Out-Null; Start-Sleep -Milliseconds 500; $p.CloseMainWindow() | Out-Null }
        default { $p.CloseMainWindow() | Out-Null }
    }
    if (-not $p.WaitForExit(15000)) { $p.Kill(); $p.WaitForExit() }
    $code = $p.ExitCode
    $status = switch ($code) { 0 { "ok" } -1073741819 { "CRASH (access violation)" } -1073740771 { "CRASH (in window callback)" } default { "exit $code" } }
    "run $run : $status"
}
"Crash dumps: $env:LOCALAPPDATA\Temp\<companyName>\<productName>\Crashes  (inspect with scripts/diagnostics/minidump-info.py)"
