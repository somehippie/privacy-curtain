# Copyright 2026 Paolo Bonaccorsi (somehippie), https://github.com/somehippie/privacy-curtain
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Turns the privacy curtain on: a black screen on every monitor, physical keyboard and mouse blocked,
  Claude's own clicks, typing and screenshots unaffected.

.DESCRIPTION
  Ways back in, any one of which is enough:
    - type your PIN, then Enter, on the physical keyboard
    - run curtain-off.ps1 (for example from Remote Control)
    - wait for the timer, if one was set (by default there is none)
    - Ctrl+Alt+Del, or the physical power button: neither is ever intercepted

  Lock-on-kill: if the curtain is ended any other way (Task Manager's End task, a crash, a lost watchdog), it
  locks Windows, so getting past it leads to the Windows sign-in rather than the desktop. -NoLockOnKill
  turns that off.

.PARAMETER NoLockOnKill
  Leave Windows unlocked when the curtain is ended some way other than the four above.

.PARAMETER Hours
  Close automatically after this many hours (at most 24; fractions are fine). The default, 0, is no
  timer: the curtain stays up until it is unlocked.

.PARAMETER Minutes
  Close automatically after this many minutes instead (handy for a test: -Minutes 2).

.PARAMETER Restart
  Replace a curtain that is already running instead of refusing.

.EXAMPLE
  .\curtain-on.ps1            # no timer
.EXAMPLE
  .\curtain-on.ps1 -Hours 3
.EXAMPLE
  .\curtain-on.ps1 -Minutes 2
#>
[CmdletBinding()]
param(
    [double]$Hours = 0,
    [double]$Minutes = 0,
    [switch]$Restart,
    # Leave Windows unlocked if the curtain is ended some way other than the PIN, curtain-off, the timer or a
    # shutdown. By default such an ending locks Windows (lock-on-kill). Test runs (-LocalDir) never lock.
    [switch]$NoLockOnKill,
    # The two below are for test-curtain.ps1 only.
    [string]$LocalDir,
    [string[]]$ExtraArgs
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'curtain-common.ps1')
$testRun = [bool]$LocalDir
if (-not $LocalDir) { $LocalDir = $script:CurtainLocal }
$LocalDir = $LocalDir.TrimEnd('\')

# 0 seconds is no timer (the default): the curtain stays up until it is unlocked.
if ($Minutes -gt 0) { $seconds = [int][math]::Round($Minutes * 60) } else { $seconds = [int][math]::Round($Hours * 3600) }
if ($Hours -lt 0 -or $Minutes -lt 0 -or ($seconds -ne 0 -and ($seconds -lt 10 -or $seconds -gt 86400))) {
    Write-Host 'The timer must be between 10 seconds and 24 hours, or 0 for none. Nothing was started.'
    exit 2
}

if (Test-CurtainRunning) {
    if (-not $Restart) {
        $state = Read-CurtainState $LocalDir
        if ($state -and $state.deadlineUtc) {
            $until = ([datetime]$state.deadlineUtc).ToLocalTime()
            Write-Host ("The curtain is already on (pid {0}), closing by itself at {1:t}. Use -Restart to replace it." -f $state.pid, $until)
        } elseif ($state) {
            Write-Host ("The curtain is already on (pid {0}), with no timer. Use -Restart to replace it." -f $state.pid)
        } else {
            Write-Host 'The curtain is already on. Use -Restart to replace it.'
        }
        exit 3
    }
    & (Join-Path $PSScriptRoot 'curtain-off.ps1') | Out-Null
    if (Test-CurtainRunning) {
        Write-Host 'Could not close the running curtain. Nothing was started.'
        exit 1
    }
}

& (Join-Path $PSScriptRoot 'build.ps1')

$pinFile = Join-Path $LocalDir 'pin.hash'
if (-not (Test-Path $pinFile)) {
    Write-Host 'No unlock PIN is set yet, so the curtain will not start (there would be no way to unlock it at the keyboard).'
    Write-Host "At the PC, run:  & '$(Join-Path $PSScriptRoot 'curtain-setpin.ps1')'"
    exit 4
}

New-Item -ItemType Directory -Force -Path $LocalDir | Out-Null
$stateFile = Join-Path $LocalDir 'state.json'
Remove-Item $stateFile -Force -ErrorAction SilentlyContinue

$argList = @('--seconds', "$seconds", '--local-dir', "`"$LocalDir`"")
if (-not $testRun -and -not $NoLockOnKill) { $argList += '--lock-on-kill' }
if ($ExtraArgs) { $argList += $ExtraArgs }
$proc = Start-Process -FilePath $script:CurtainExe -ArgumentList $argList -PassThru

# Wait for the curtain to say it is fully up (windows shown, hooks installed, watchdog running).
$giveUp = (Get-Date).AddSeconds(15)
$state = $null
while ((Get-Date) -lt $giveUp) {
    if ($proc.HasExited) { break }
    $state = Read-CurtainJson $stateFile
    if ($state -and $state.pid -eq $proc.Id) { break }
    $state = $null
    Start-Sleep -Milliseconds 100
}

if (-not $state) {
    if ($proc.HasExited) {
        Write-Host ("The curtain did not start: {0}." -f (Get-CurtainExitMeaning $proc.ExitCode))
    } else {
        Write-Host 'The curtain did not report ready within 15 seconds. Closing it.'
        & (Join-Path $PSScriptRoot 'curtain-off.ps1') -Force | Out-Null
    }
    Get-CurtainLogTail 6 $LocalDir | ForEach-Object { Write-Host "  $_" }
    exit 1
}

Write-Host ("Curtain is ON (pid {0}), covering {1} monitor(s): {2}" -f $state.pid, $state.monitors, $state.layout)
if ($state.deadlineUtc) {
    $until = ([datetime]$state.deadlineUtc).ToLocalTime()
    Write-Host ("Closes by itself at {0:t} (in {1})." -f $until, (Format-CurtainSpan $seconds))
} else {
    Write-Host 'No timer: it stays up until it is unlocked.'
}
Write-Host 'Unlock at the PC : type your PIN, then Enter.'
Write-Host "Unlock remotely  : & '$(Join-Path $PSScriptRoot 'curtain-off.ps1')'"
Write-Host "Event log        : & '$(Join-Path $PSScriptRoot 'curtain-log.ps1')'"
Write-Host 'Keep-awake       : sleep, display-off and screen saver are on hold until the curtain closes.'

# Glanceable info on screen: CPU/RAM/network, uptime and disk are live from inside the curtain; the local
# forecast (three days, plus the next hours) and the weather map (radar and satellite, the last hour) are
# fetched here in the background, keyless and never fatal, and refreshed every 30 and every 5 minutes for
# as long as this curtain is up. The curtain picks each refresh up live.
try {
    $wx = Join-Path $PSScriptRoot 'curtain-weather.ps1'
    Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$wx`"", '-LocalDir', "`"$LocalDir`"",
        '-Watch', '-CurtainPid', "$($state.pid)") | Out-Null
    Write-Host 'On-screen info   : CPU / RAM / network, uptime, disk, the local forecast (next 6 hours and 3 days, refreshed every 30 min) and a radar or cloud map of the last hour (every 5 min).'
} catch {
    Write-Host 'On-screen info   : CPU / RAM / network, uptime, disk.'
}

# Physical keys can still reach an administrator (elevated) window behind the curtain: warn about any.
try {
    $listFile = Join-Path $LocalDir 'elevated.txt'
    Remove-Item $listFile -Force -ErrorAction SilentlyContinue
    Start-Process -FilePath $script:CurtainExe -ArgumentList @('--list-elevated', '--local-dir', "`"$LocalDir`"", '--out', "`"$listFile`"") -Wait
    $elevated = @(Get-Content $listFile -ErrorAction SilentlyContinue | Where-Object { $_ })
    Remove-Item $listFile -Force -ErrorAction SilentlyContinue
    if ($elevated.Count -gt 0) {
        Write-Host ("WARNING: {0} administrator window(s) are open. The curtain cannot block physical keys or clicks aimed at them. Close them if you can:" -f $elevated.Count)
        foreach ($line in $elevated) {
            $f = $line -split "`t"
            Write-Host ("  - {0} (pid {1}): {2}" -f $f[1], $f[0], $f[2])
        }
    }
} catch {
    Write-Host 'Note: could not check for administrator windows.'
}

$button = Get-PowerButtonAction
if ($button -eq 'Shut down') {
    Write-Host 'Emergency        : Ctrl+Alt+Del, or the power button (set to: Shut down).'
} elseif ($button) {
    Write-Host 'Emergency        : Ctrl+Alt+Del always works.'
    Write-Host ("NOTE: the power button is set to '{0}', not 'Shut down'. Change it under Control Panel > Power Options > Choose what the power buttons do." -f $button)
} else {
    Write-Host 'Emergency        : Ctrl+Alt+Del, or the power button.'
}
exit 0
