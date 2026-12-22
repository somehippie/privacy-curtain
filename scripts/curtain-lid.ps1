# Copyright 2026 Paolo Bonaccorsi (somehippie), https://github.com/somehippie/privacy-curtain
# SPDX-License-Identifier: Apache-2.0

<#
  Optional: raise the curtain when the laptop lid closes.

  Runs hidden in the background (no admin). When the lid closes and the PC stays awake, the curtain goes up
  (unless it already is). Opening the lid doesn't lower it; unlock with the PIN as usual.

  The PC only stays awake with the lid shut if Windows' lid action is "Do nothing". Two ways:
    - Set it yourself (Control Panel > Power Options > Choose what closing the lid does), or
    - -KeepAwakeWhile claude,python : lid = "Do nothing" while any of those processes runs, "Sleep" otherwise,
      so long jobs keep running under the curtain but the laptop still sleeps in a bag when idle.

  .\scripts\curtain-lid.ps1 -Install [-KeepAwakeWhile claude] [-Hours 4]    # start now and at every sign-in (-Hours 0, the default, is no timer)
  .\scripts\curtain-lid.ps1 -Status
  .\scripts\curtain-lid.ps1 -Uninstall                                       # removes it; lid action unchanged
  Log: local\lid.log
#>
param(
  [double]$Hours = 0,
  [string[]]$KeepAwakeWhile = @(),
  [switch]$Install, [switch]$Uninstall, [switch]$Status
)
$root   = Split-Path $PSScriptRoot -Parent
$local  = Join-Path $root 'local'; New-Item -ItemType Directory -Force -Path $local | Out-Null
$log    = Join-Path $local 'lid.log'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'; $runName = 'PrivacyCurtain-Lid'
$SUB = '4f971e89-eebd-4455-a8de-9e59040e7347'; $LID = '5ca83367-6e45-459f-a27b-476b1d01c936'

function Write-Log($m) { "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  $m" | Out-File $log -Append -Encoding utf8 }
function Get-Watchers { @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object { $_.CommandLine -like '*curtain-lid.ps1*' -and $_.CommandLine -notmatch '-(Install|Uninstall|Status)' -and $_.ProcessId -ne $PID }) }

if ($Install -or $Uninstall -or $Status) {
  Get-Watchers | ForEach-Object { if ($Install -or $Uninstall) { Stop-Process -Id $_.ProcessId -Force } }
  if ($Uninstall) { Remove-ItemProperty $runKey -Name $runName -ErrorAction SilentlyContinue; 'Removed.' }
  if ($Install) {
    $args = @('-NoProfile','-ExecutionPolicy','Bypass','-WindowStyle','Hidden','-File',"`"$PSCommandPath`"",'-Hours',"$Hours")
    if ($KeepAwakeWhile) { $args += @('-KeepAwakeWhile', ($KeepAwakeWhile -join ',')) }
    Set-ItemProperty $runKey -Name $runName -Value ("conhost.exe --headless powershell.exe " + ($args -join ' '))
    Start-Process conhost.exe -ArgumentList (@('--headless','powershell.exe') + $args)
    'Installed: running now and at every sign-in.'
  }
  Start-Sleep -Seconds 2
  "Running: $((Get-Watchers).Count -gt 0)   At sign-in: $([bool](Get-ItemProperty $runKey -Name $runName -ErrorAction SilentlyContinue))"
  if (Test-Path $log) { Get-Content $log -Tail 5 }
  return
}

$mutex = New-Object System.Threading.Mutex($false, 'Local\PrivacyCurtain-Lid')
if (-not $mutex.WaitOne(0)) { exit 0 }

# Lid notifications (GUID_LIDSWITCH_STATE_CHANGE) on a hidden window in its own thread.
if (-not ('CurtainLid' -as [type])) {
  Add-Type -ReferencedAssemblies System.Windows.Forms @'
using System; using System.Runtime.InteropServices; using System.Threading; using System.Windows.Forms;
using System.Collections.Concurrent;
public class CurtainLid : Form {
  [DllImport("user32.dll")] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, int flags);
  [StructLayout(LayoutKind.Sequential, Pack = 4)] struct PBS { public Guid PowerSetting; public int DataLength; public byte Data; }
  static Guid LidGuid = new Guid("BA3E0F4D-B817-4094-A2D1-D56379E6A0F3");
  public static ConcurrentQueue<int> LidEvents = new ConcurrentQueue<int>();   // 0 = closed, 1 = open
  public static long Reg = -1;
  public static void Start() { var t = new Thread(() => Application.Run(new CurtainLid())); t.IsBackground = true; t.SetApartmentState(ApartmentState.STA); t.Start(); }
  protected override void SetVisibleCore(bool v) { if (!IsHandleCreated) CreateHandle(); base.SetVisibleCore(false); }
  protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Reg = RegisterPowerSettingNotification(Handle, ref LidGuid, 0).ToInt64(); }
  protected override void WndProc(ref Message m) {
    if (m.Msg == 0x218 && m.WParam.ToInt32() == 0x8013) {
      var s = (PBS)Marshal.PtrToStructure(m.LParam, typeof(PBS));
      if (s.PowerSetting == LidGuid) LidEvents.Enqueue(s.Data);
    }
    base.WndProc(ref m);
  }
}
'@
}
[CurtainLid]::Start(); Start-Sleep -Seconds 2
Write-Log "started (curtain $(if ($Hours -gt 0) { "$Hours h" } else { 'no timer' }); keep awake while: $(if ($KeepAwakeWhile) { $KeepAwakeWhile -join ', ' } else { 'not managed' })); listener registered: $([CurtainLid]::Reg -gt 0)"

$lidMode = -1; $first = $true; $closed = $false; $lastCheck = [datetime]::MinValue
while ($true) {
  if ($KeepAwakeWhile -and ((Get-Date) - $lastCheck).TotalSeconds -ge 15) {
    $lastCheck = Get-Date
    $want = if (Get-Process -Name $KeepAwakeWhile -ErrorAction SilentlyContinue) { 0 } else { 1 }
    if ($want -ne $lidMode) {
      powercfg /setacvalueindex SCHEME_CURRENT $SUB $LID $want; powercfg /setdcvalueindex SCHEME_CURRENT $SUB $LID $want; powercfg /setactive SCHEME_CURRENT
      $lidMode = $want; Write-Log ("lid action -> " + $(if ($want) { 'Sleep' } else { 'Do nothing' }))
    }
  }
  $ev = 0
  while ([CurtainLid]::LidEvents.TryDequeue([ref]$ev)) {
    if ($first) { $first = $false; $closed = ($ev -eq 0); continue }   # Windows reports the current state on registration
    if ($ev -eq 0 -and -not $closed) {
      $closed = $true; Write-Log 'lid closed'
      if ((& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'curtain-status.ps1') 2>$null | Out-String) -match 'Curtain is ON') { Write-Log 'curtain already up' }
      else { Start-Process powershell.exe -WindowStyle Hidden -ArgumentList '-NoProfile','-ExecutionPolicy','Bypass','-File',"`"$(Join-Path $PSScriptRoot 'curtain-on.ps1')`"",'-Hours',"$Hours"; Write-Log "curtain raised ($(if ($Hours -gt 0) { "$Hours h" } else { 'no timer' }))" }
    } elseif ($ev -eq 1 -and $closed) { $closed = $false; Write-Log 'lid opened' }
  }
  Start-Sleep -Milliseconds 500
}
