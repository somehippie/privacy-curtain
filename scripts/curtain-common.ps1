# Copyright 2026 Paolo Bonaccorsi (somehippie), https://github.com/somehippie/privacy-curtain
# SPDX-License-Identifier: Apache-2.0

# Shared helpers for curtain-on, curtain-launch, curtain-setpin, curtain-status and the tests.
#
# curtain-off.ps1 deliberately does NOT load this file. The remote unlock has to keep working
# even if something in here is broken.

$script:CurtainRoot  = Split-Path -Parent $PSScriptRoot
$script:CurtainExe   = Join-Path $script:CurtainRoot 'bin\ClaudeCurtain.exe'
$script:CurtainLocal = Join-Path $script:CurtainRoot 'local'
$script:CurtainRemoteName = 'privacy-curtain'   # the name the launcher gives the Remote Control it starts

function Get-CurtainProcess {
    # Every running curtain process (the curtain and its watchdog).
    @(Get-Process -Name 'ClaudeCurtain' -ErrorAction SilentlyContinue | Where-Object {
        $path = $null
        try { $path = $_.Path } catch { }
        (-not $path) -or ($path -ieq $script:CurtainExe)
    })
}

function Test-CurtainRunning {
    # True only while a real curtain is up. (The short "While you were away" window uses the same exe
    # but does not count.)
    $m = $null
    try {
        if ([System.Threading.Mutex]::TryOpenExisting('Local\ClaudeCurtain.Instance', [ref]$m)) { $m.Dispose(); return $true }
    } catch { }
    return $false
}

function Read-CurtainJson([string]$File) {
    if (-not (Test-Path $File)) { return $null }
    try { Get-Content $File -Raw -ErrorAction Stop | ConvertFrom-Json } catch { $null }
}

function Read-CurtainState([string]$LocalDir = $script:CurtainLocal) {
    # The state file of a curtain that is really running, or $null. A file left by a killed curtain is ignored.
    $state = Read-CurtainJson (Join-Path $LocalDir 'state.json')
    if (-not $state) { return $null }
    $proc = Get-Process -Id $state.pid -ErrorAction SilentlyContinue
    if (-not $proc -or $proc.ProcessName -ne 'ClaudeCurtain') { return $null }
    $state
}

function Get-PowerButtonAction {
    # Read-only. What the physical power button does right now, or $null if it cannot be read.
    try {
        $out = & "$env:WINDIR\System32\powercfg.exe" /qh SCHEME_CURRENT SUB_BUTTONS PBUTTONACTION
        $line = $out | Where-Object { $_ -match 'Current AC Power Setting Index:\s*0x([0-9a-fA-F]+)' } | Select-Object -First 1
        if (-not $line) { return $null }
        [void]($line -match '0x([0-9a-fA-F]+)')
        switch ([Convert]::ToInt32($Matches[1], 16)) {
            0 { 'Do nothing' }
            1 { 'Sleep' }
            2 { 'Hibernate' }
            3 { 'Shut down' }
            4 { 'Turn off the display' }
            default { $null }
        }
    } catch { $null }
}

function Format-CurtainSpan([double]$Seconds) {
    $s = [int][math]::Round($Seconds)
    if ($s -lt 0) { $s = 0 }
    if ($s -ge 3600) { return ('{0} h {1} min' -f [int][math]::Floor($s / 3600), [int][math]::Floor(($s % 3600) / 60)) }
    if ($s -ge 60) { return ('{0} min {1} s' -f [int][math]::Floor($s / 60), ($s % 60)) }
    return "$s s"
}

function Get-CurtainExitMeaning([int]$Code) {
    switch ($Code) {
        2  { 'bad arguments' }
        3  { 'a curtain is already running' }
        4  { 'no usable PIN is set. Run curtain-setpin.ps1 at the PC first' }
        5  { 'the windows could not be hidden from screen capture (needs Windows 10 version 2004 or later)' }
        6  { 'the keyboard/mouse hooks could not be installed' }
        7  { 'the watchdog process could not be started' }
        default { "exit code $Code" }
    }
}

function Get-CurtainLogTail([int]$Lines = 8, [string]$LocalDir = $script:CurtainLocal) {
    $log = Join-Path $LocalDir 'curtain.log'
    if (Test-Path $log) { Get-Content $log -Tail $Lines }
}

# ------------------------------------------------------------------ Claude Code Remote Control (for the launcher)

function Get-ClaudeSession([string]$SessionsDir) {
    # Read-only. The Claude Code sessions running on this PC, from the list Claude Code keeps of them: one
    # small JSON file per session in ~\.claude\sessions (or under CLAUDE_CONFIG_DIR). RemoteControl is true
    # when Remote Control is on in the session, however it was turned on (claude --remote-control, or
    # /remote-control typed in it): the session then has a bridge session. A file left by a session that has
    # ended is skipped, and so is one whose process id now belongs to another process (the start times differ).
    if (-not $SessionsDir) {
        $config = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $env:USERPROFILE '.claude' }
        $SessionsDir = Join-Path $config 'sessions'
    }
    $found = New-Object System.Collections.Generic.List[object]
    if (Test-Path -LiteralPath $SessionsDir) {
        foreach ($file in @(Get-ChildItem -LiteralPath $SessionsDir -Filter '*.json' -File -ErrorAction SilentlyContinue)) {
            $j = $null
            try { $j = [System.IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json } catch { continue }
            if (-not $j -or -not $j.pid) { continue }
            $proc = Get-Process -Id ([int]$j.pid) -ErrorAction SilentlyContinue
            if (-not $proc) { continue }
            $started = $null
            try { $started = $proc.StartTime } catch { }
            $recorded = 0L
            if ($started -and $j.procStart -and [long]::TryParse([string]$j.procStart, [ref]$recorded) -and
                [Math]::Abs($started.ToFileTimeUtc() - $recorded) -gt 20000000) { continue }
            $found.Add([pscustomobject]@{
                Pid           = [int]$j.pid
                Name          = [string]$j.name
                Folder        = [string]$j.cwd
                Started       = $started
                RemoteControl = -not [string]::IsNullOrEmpty([string]$j.bridgeSessionId)
                Server        = $false
                Curtain       = ([string]$j.name -eq $script:CurtainRemoteName)
            })
        }
    }
    # A session started with claude --remote-control (or claude remote-control) counts whatever the list says,
    # in case another Claude Code version keeps the list differently. "claude remote-control", the subcommand,
    # is server mode: it makes this PC a place to start new sessions from the phone or claude.ai (Server).
    # Curtain: started by the launcher, which names what it starts $script:CurtainRemoteName.
    try {
        foreach ($p in @(Get-CimInstance Win32_Process -Filter "Name = 'claude.exe'" -ErrorAction Stop)) {
            $cmd = [string]$p.CommandLine
            if ($cmd -notmatch '(^|\s)(--)?remote-control(\s|=|$)') { continue }
            $server = $cmd -match '(^|\s)remote-control(\s|$)'
            $name = ''
            if ($cmd -match '--(remote-control|name)[\s=]+"?([^\s"-][^\s"]*)') { $name = $Matches[2] }
            $ours = $name -eq $script:CurtainRemoteName
            $known = @($found | Where-Object { $_.Pid -eq [int]$p.ProcessId })
            if ($known.Count -gt 0) {
                $known[0].RemoteControl = $true; $known[0].Server = $server; $known[0].Curtain = $known[0].Curtain -or $ours
                continue
            }
            $found.Add([pscustomobject]@{ Pid = [int]$p.ProcessId; Name = $name; Folder = ''; Started = $p.CreationDate
                                          RemoteControl = $true; Server = $server; Curtain = $ours })
        }
    } catch { }
    $found.ToArray()
}

function Format-ClaudeSession($Session) {
    # "my-project (since 11:27 AM)": the folder it runs in (or its name), and when it started.
    $where = if ($Session.Folder -and $Session.Folder.TrimEnd('\') -ieq $env:USERPROFILE.TrimEnd('\')) { 'your user folder' }
             elseif ($Session.Folder) { Split-Path -Leaf $Session.Folder.TrimEnd('\') }
             elseif ($Session.Name) { $Session.Name }
             else { "process $($Session.Pid)" }
    if (-not $Session.Started) { return $where }
    $t = $Session.Started.ToString('t')
    if ($Session.Started.Date -ne (Get-Date).Date) { $t = $Session.Started.ToString('ddd') + ' ' + $t }
    "$where (since $t)"
}

function Get-RemoteControlAdvice($Sessions, [bool]$ClaudeFound) {
    # Which Remote Control mode the launcher's dialog starts on (Mode: off, session or server), whether it can
    # be changed (Enabled: Claude Code is installed), and a line on what is already running (Note; the dialog
    # puts its own line on what the chosen mode does in front of it). Server, the default, unless server
    # mode is already running here, or the session the launcher's Session mode opens is: then Off, so launching
    # the curtain again does not pile up windows. Any other session with Remote Control on is named but leaves
    # Server: it can't start new sessions on this PC from the phone.
    $servers = @($Sessions | Where-Object { $_.RemoteControl -and $_.Server })
    $ours = @($Sessions | Where-Object { $_.RemoteControl -and -not $_.Server -and $_.Curtain })
    $on = @($Sessions | Where-Object { $_.RemoteControl -and -not $_.Server -and -not $_.Curtain })
    $off = @($Sessions | Where-Object { -not $_.RemoteControl })
    $list = {
        param($s)
        $names = @($s | ForEach-Object { Format-ClaudeSession $_ })
        if ($names.Count -le 1) { return ($names -join '') }
        ($names[0..($names.Count - 2)] -join ', ') + ' and ' + $names[-1]
    }
    if ($servers.Count -gt 0) {
        return [pscustomobject]@{ Mode = 'off'; Enabled = $ClaudeFound
                                  Note = "Server mode is already running here: $(& $list $servers)." }
    }
    if (-not $ClaudeFound) {
        return [pscustomobject]@{ Mode = 'off'; Enabled = $false
                                  Note = "Claude Code isn't installed here, so there's no Remote Control to start." }
    }
    if ($ours.Count -gt 0) {
        return [pscustomobject]@{ Mode = 'off'; Enabled = $true
                                  Note = "The curtain's Remote Control session is already running: $(& $list $ours)." }
    }
    if ($on.Count -gt 0) {
        return [pscustomobject]@{ Mode = 'server'; Enabled = $true
                                  Note = "Remote Control is already on in $(& $list $on)." }
    }
    if ($off.Count -gt 0) {
        return [pscustomobject]@{ Mode = 'server'; Enabled = $true
                                  Note = "Claude Code is open here, in $(& $list $off), without Remote Control." }
    }
    [pscustomobject]@{ Mode = 'server'; Enabled = $true; Note = '' }
}

function Get-RemoteControlCommand([string]$Mode, [bool]$Update, [string]$Claude) {
    # The PowerShell command the launcher runs in a terminal for a Remote Control mode, or $null for off.
    # Server: claude remote-control --name privacy-curtain, which makes this PC a place to start new sessions
    # from the phone or claude.ai. Session: claude --remote-control privacy-curtain, one interactive session
    # and nothing more. With Update (the dialog's "Update Claude Code first", ticked unless unticked), claude
    # update runs first; ';' rather than '&&', so Remote Control starts even if the update fails (offline, say).
    # --spawn=same-dir answers the "Spawn mode [1/2]" question server mode asks the first time in a folder (and
    # again if the saved choice is lost), which otherwise holds the server until someone presses 1 at a keyboard
    # the curtain is covering.
    if ($Mode -notin @('server', 'session')) { return $null }
    $q = "& '$($Claude -replace "'", "''")'"
    $run = if ($Mode -eq 'server') { "$q remote-control --name $script:CurtainRemoteName --spawn=same-dir" }
           else { "$q --remote-control $script:CurtainRemoteName" }
    if ($Update) { "$q update; $run" } else { $run }
}
