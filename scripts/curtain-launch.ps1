# Copyright 2026 Paolo Bonaccorsi (somehippie), https://github.com/somehippie/privacy-curtain
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Desktop-friendly launcher for the privacy curtain: asks how long, then turns it on.

.DESCRIPTION
  Meant to sit behind a desktop shortcut. It opens a small dialog asking how long the curtain
  should stay up: No limit (the default), or 1, 2, 4, 8 or 12 hours. Then it starts the curtain
  with no console window by calling curtain-on.ps1 -Hours <n> (0 for no limit). Cancel the dialog
  and nothing happens.

  The dialog is drawn by the curtain itself (ClaudeCurtain.exe --ask-launch), in the curtain's
  own design: a dark window with the choice as a large figure and the time the curtain will close.
  The other choices wait behind a "Set a time limit" button until asked for, then fill its row. The
  arrow keys move along the choices (0 is No limit; 1, 2, 4 and 8 pick those hours), Tab moves,
  Space presses or ticks what has the focus, Enter raises the curtain, Esc cancels.

  Like curtain-on, it refuses to start when no unlock PIN is set, since there would be no way
  to unlock at the keyboard. No admin rights are needed and nothing is installed.

  The dialog also chooses Claude Code Remote Control: Off, Session or Server (it used to be an
  on/off switch for server mode). Session and Server update Claude Code first (claude update) while
  its "Update Claude Code first" box is ticked, as it is each time the dialog opens; untick it to
  start the version already installed. Then, just before the curtain goes up, they open a Windows
  Terminal window that the curtain covers:
    Server   claude remote-control --name privacy-curtain --spawn=same-dir. Server mode: new sessions
             can be started on this PC from the phone or claude.ai, as many as needed, so one that
             ends does not lock you out. The default.
    Session  claude --remote-control privacy-curtain. One interactive session to drive from the phone;
             nothing else can be started remotely, so less is open, but if it ends there is no way
             back in until the curtain closes.
  It starts on Off when server mode, or the curtain's own session, is already running on this PC,
  so launching the curtain again does not pile up windows; the lines under it say which. Without
  Claude Code installed it is Off and greyed out. Starting it is best-effort: a problem never stops
  the curtain.

  All paths are resolved from $PSScriptRoot, so this script carries no machine-specific paths.

.PARAMETER Preview
  Draw the dialog, as it would open now, into this PNG instead of showing it, and stop there.
  Nothing is started. For checking its layout.
#>
[CmdletBinding()]
param(
    [string]$Preview
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'curtain-common.ps1')

function Show-Note([string]$Text, [string]$Icon = 'Information') {
    # Only for the rare problems. Sharp text on a scaled display needs the process to be DPI aware.
    Add-Type -AssemblyName System.Windows.Forms
    try {
        Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
namespace CurtainLaunch { public static class Dpi { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); } }
'@
        [void][CurtainLaunch.Dpi]::SetProcessDPIAware()
    } catch { }
    [System.Windows.Forms.Application]::EnableVisualStyles()
    [System.Windows.Forms.MessageBox]::Show(
        $Text, 'Privacy Curtain',
        [System.Windows.Forms.MessageBoxButtons]::OK,
        [System.Windows.Forms.MessageBoxIcon]::$Icon) | Out-Null
}

function Show-LaunchDialog([string]$Hours, $Advice, [string]$PreviewFile) {
    # The dialog lives in the curtain's exe. It gets what is known here in a small file (the hours to
    # start from, 0 for no limit, the Remote Control mode to start on, the note under it) and, on "Raise curtain", writes
    # the chosen hours, mode (off, session or server) and update (on or off) back into the same file and
    # exits 0; Cancel or Esc exit 20. Returns the hours, the mode and whether to update first, or $null on
    # Cancel. With PreviewFile it only draws the dialog into that PNG and returns its size.
    $ask = Join-Path $env:TEMP ('curtain-launch-{0}.txt' -f $PID)
    $remote = if (-not $Advice.Enabled) { 'unavailable' } else { $Advice.Mode }
    [System.IO.File]::WriteAllLines($ask, [string[]]@("hours=$Hours", "remote=$remote", "note=$($Advice.Note)"),
                                    (New-Object System.Text.UTF8Encoding $false))
    try {
        $exeArgs = @('--ask-launch', "`"$ask`"")
        if ($PreviewFile) { $exeArgs += @('--render-preview', "`"$PreviewFile`"") }
        $proc = Start-Process -FilePath $script:CurtainExe -ArgumentList $exeArgs -Wait -PassThru
        if ($PreviewFile) {
            if ($proc.ExitCode -ne 0 -or -not (Test-Path $PreviewFile)) { return $null }
            Add-Type -AssemblyName System.Drawing
            $img = [System.Drawing.Image]::FromFile($PreviewFile)
            try { return $img.Size } finally { $img.Dispose() }
        }
        if ($proc.ExitCode -eq 20) { return $null }
        if ($proc.ExitCode -ne 0) { throw "the dialog closed with code $($proc.ExitCode)" }
        $answer = @{}
        foreach ($line in [System.IO.File]::ReadAllLines($ask)) {
            $kv = $line -split '=', 2
            if ($kv.Count -eq 2) { $answer[$kv[0].Trim()] = $kv[1].Trim() }
        }
        $h = 0.0
        if (-not [double]::TryParse([string]$answer['hours'], [System.Globalization.NumberStyles]::Float,
                                    [System.Globalization.CultureInfo]::InvariantCulture, [ref]$h) -or $h -lt 0 -or $h -gt 24 -or ($h -gt 0 -and $h -lt 1)) {
            throw "the dialog answered '$($answer['hours'])' hours"
        }
        $mode = [string]$answer['remote']
        if ($mode -notin @('off', 'session', 'server')) { throw "the dialog answered Remote Control '$mode'" }
        return @{ Ok = $true; Hours = $h; RemoteMode = $mode; Update = ([string]$answer['update'] -ne 'off') }
    } finally {
        Remove-Item -LiteralPath $ask -Force -ErrorAction SilentlyContinue
    }
}

# Same rule as curtain-on: no PIN, no start.
if (-not $Preview -and -not (Test-Path (Join-Path $script:CurtainLocal 'pin.hash'))) {
    Show-Note "No unlock PIN is set yet, so the curtain will not start (there would be no way to unlock it at the keyboard).`n`nAt the PC, run curtain-setpin.ps1 first, then try again." 'Warning'
    return
}
if (-not (Test-Path $script:CurtainExe)) {
    Show-Note "The curtain is not built yet ($script:CurtainExe is missing).`n`nRun scripts\build.ps1 first, then try again." 'Warning'
    return
}

# Where Claude Code is, and whether a session here already has Remote Control on.
$claude = (Get-Command 'claude' -ErrorAction SilentlyContinue).Source
if (-not $claude) { $claude = Join-Path $env:USERPROFILE '.local\bin\claude.exe' }
$claudeFound = Test-Path $claude
$sessions = @()
try { $sessions = @(Get-ClaudeSession) } catch { }
$advice = Get-RemoteControlAdvice $sessions $claudeFound

if ($Preview) {
    $size = Show-LaunchDialog '0' $advice $Preview
    Write-Host ("Drew the dialog ({0} x {1}) into {2}. Remote Control starts on {3}{4}" -f $size.Width, $size.Height, $Preview,
                $(if ($advice.Enabled) { $advice.Mode } else { 'off (unavailable)' }), $(if ($advice.Note) { ": $($advice.Note)" } else { '.' }))
    return
}
try {
    $result = Show-LaunchDialog '0' $advice
} catch {
    Show-Note "The curtain's dialog could not open: $($_.Exception.Message).`n`nFor details, run curtain-log.ps1 at the PC." 'Error'
    return
}
if (-not $result) { return }
$hours = $result.Hours

# Start Claude Code Remote Control first, so this PC is reachable (e.g. to run curtain-off.ps1
# remotely) by the time the screen goes dark: a Windows Terminal window that updates Claude Code
# (claude update), unless the dialog's box was unticked, and then runs it in the chosen mode
# (Get-RemoteControlCommand, in curtain-common.ps1, has the commands). The curtain covers the window.
# Best-effort: never blocks the curtain.
$repoRoot = $script:CurtainRoot   # the repository root (the folder above scripts\)
$wt = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\wt.exe'
$serverCmd = Get-RemoteControlCommand $result.RemoteMode $result.Update $claude
if ($serverCmd) {
    try {
        if ((Test-Path $wt) -and $claudeFound) {
            # One argument string. Start-Process joins an array with spaces and adds no quotes, so the
            # title must carry its own quotes: unquoted, wt took only "Privacy" as the title and tried
            # to run "Curtain Remote ..." as the command (0x80070002). wt reads a bare ';' as the start of
            # its own next command (a new tab), so it is escaped as '\;' here.
            $wtArgs = "-d `"$repoRoot`" --title `"Privacy Curtain Remote`" powershell.exe -NoProfile -NoExit -Command `"$($serverCmd -replace ';', '\;')`""
            Start-Process -FilePath $wt -ArgumentList $wtArgs | Out-Null
        } elseif ($claudeFound) {
            # No Windows Terminal: the same in its own minimized console.
            Start-Process -FilePath 'powershell.exe' -WorkingDirectory $repoRoot -WindowStyle Minimized `
                -ArgumentList @('-NoProfile', '-NoExit', '-Command', "`"$serverCmd`"") | Out-Null
        } else {
            Show-Note "Remote Control was not started: the 'claude' CLI could not be found. The curtain will still go up." 'Warning'
        }
    } catch {
        Show-Note "Remote Control could not be started: $($_.Exception.Message). The curtain will still go up." 'Warning'
    }
}

# Start the curtain in a hidden PowerShell so no console window appears.
$curtainOn = Join-Path $PSScriptRoot 'curtain-on.ps1'
$hoursArg  = $hours.ToString([System.Globalization.CultureInfo]::InvariantCulture)
$proc = Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -PassThru -Wait -ArgumentList @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-WindowStyle', 'Hidden',
    '-File', "`"$curtainOn`"", '-Hours', $hoursArg)

switch ($proc.ExitCode) {
    0 { }  # Up and running; the curtain is now visible, so stay quiet.
    3 { Show-Note 'The curtain is already on.' 'Information' }
    default {
        Show-Note "The curtain could not start (code $($proc.ExitCode)).`n`nFor details, run curtain-log.ps1 at the PC." 'Error'
    }
}
