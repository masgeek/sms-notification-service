#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Installs the FeeSyncer installer on a Windows machine and checks the versioned layout. IITA Internal Use.
.DESCRIPTION
  Meant for the CI runner (it registers and deletes real Windows services, so do not run it on a machine you use).
  Covers: fresh install, upgrade from the old flat layout, reinstall, and uninstall.
  The installer is compiled against placeholder binaries, so services are registered but never started.
#>
param(
    [Parameter(Mandatory)] [string]$Installer,
    [Parameter(Mandatory)] [string]$Version,
    [string]$AppDir = 'C:\FeeSyncerSmoke'
)

$ErrorActionPreference = 'Stop'
$logDir = Join-Path $env:TEMP 'feesyncer-smoke'
New-Item -ItemType Directory -Force $logDir | Out-Null

function Assert([bool]$condition, [string]$message) {
    if (-not $condition) { throw "FAILED: $message" }
    Write-Host "ok  $message"
}

function Invoke-Setup([string]$name) {
    $log = Join-Path $logDir "$name.log"
    $sw = [Diagnostics.Stopwatch]::StartNew()
    # No -Wait: it also waits for processes the installer spawned. Bounded wait on the installer itself.
    $p = Start-Process $Installer -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOSTARTTRAY=1 /DIR=`"$AppDir`" /LOG=`"$log`"" -PassThru
    if (-not $p.WaitForExit(180000)) {
        if (Test-Path $log) { Get-Content $log -Tail 60 }
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        throw "FAILED: installer step '$name' did not finish within 180 s"
    }
    Write-Host ("time {0}: {1:n1}s" -f $name, $sw.Elapsed.TotalSeconds)
    if ($p.ExitCode -ne 0) {
        if (Test-Path $log) { Get-Content $log -Tail 60 }
        throw "FAILED: installer step '$name' exited with $($p.ExitCode)"
    }
}

function Get-BinPath([string]$service) {
    (sc.exe qc $service | Select-String 'BINARY_PATH_NAME').ToString()
}

function Assert-VersionedLayout([string]$step) {
    $current = Get-Item (Join-Path $AppDir 'current') -ErrorAction Stop
    Assert ($current.LinkType -eq 'Junction') "$step : current is a junction"
    Assert ($current.Target -match [regex]::Escape("versions\$Version") + '$') "$step : current points at versions\$Version (was $($current.Target))"
    foreach ($file in 'FeeSyncer.Sms.exe', 'Agent\FeeSyncer.Agent.exe') {
        Assert (Test-Path (Join-Path $AppDir "current\$file")) "$step : current\$file exists"
    }
    Assert (Test-Path (Join-Path $AppDir 'launcher\FeeSyncer.TrayLauncher.exe')) "$step : tray launcher is installed outside the versioned folders"
    $layout = (Get-ItemProperty 'HKLM:\SOFTWARE\Munywele\FeeSyncer').LayoutVersion
    Assert ($layout -eq 1) "$step : registry LayoutVersion is 1"
    Assert ((Get-BinPath 'FeeSyncer.Sms') -match [regex]::Escape('current\FeeSyncer.Sms.exe')) "$step : Sms service runs from current"
    Assert ((Get-BinPath 'FeeSyncer.Agent') -match [regex]::Escape('current\Agent\FeeSyncer.Agent.exe')) "$step : Agent service runs from current"
}

function Remove-Leftovers {
    foreach ($svc in 'FeeSyncer.Sms', 'FeeSyncer.Agent') {
        if (Get-Service $svc -ErrorAction SilentlyContinue) { sc.exe delete $svc | Out-Null }
    }
    if (Test-Path $AppDir) {
        cmd /c rmdir "$AppDir\current" 2>$null
        Remove-Item $AppDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Remove-Leftovers

# 1. Fresh install -----------------------------------------------------------------------------
Write-Host '== fresh install'
Invoke-Setup 'fresh'
Assert-VersionedLayout 'fresh'
Assert (-not (Test-Path (Join-Path $AppDir 'FeeSyncer.Sms.exe'))) 'fresh : no binaries in the app root'

# 2. Reinstall over a versioned install (also what the Tray self-update does) ---------------------
Write-Host '== reinstall'
Invoke-Setup 'reinstall'
Assert-VersionedLayout 'reinstall'

# 3. Uninstall ----------------------------------------------------------------------------------
Write-Host '== uninstall'
$unins = Get-ChildItem $AppDir -Filter 'unins*.exe' | Select-Object -First 1
Assert ($null -ne $unins) 'uninstaller exists'
$u = Start-Process $unins.FullName -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -PassThru
Assert ($u.WaitForExit(120000)) 'uninstaller finished within 120 s'
Assert ($u.ExitCode -eq 0) "uninstaller exit code ($($u.ExitCode))"
Start-Sleep -Seconds 3
Assert (-not (Get-Service 'FeeSyncer.Sms' -ErrorAction SilentlyContinue)) 'uninstall : Sms service removed'
Assert (-not (Get-Service 'FeeSyncer.Agent' -ErrorAction SilentlyContinue)) 'uninstall : Agent service removed'
Assert (-not (Test-Path (Join-Path $AppDir 'current'))) 'uninstall : current link removed'
Assert (-not (Test-Path (Join-Path $AppDir 'versions'))) 'uninstall : versions removed'
Assert (-not (Test-Path (Join-Path $AppDir 'launcher'))) 'uninstall : launcher removed'
Remove-Leftovers

# 4. Upgrade from the old flat layout -----------------------------------------------------------
Write-Host '== upgrade from flat layout'
foreach ($dir in '', 'Agent', 'Tray', 'Console') {
    New-Item -ItemType Directory -Force (Join-Path $AppDir $dir) | Out-Null
}
'old' | Set-Content (Join-Path $AppDir 'FeeSyncer.Sms.exe')
'old' | Set-Content (Join-Path $AppDir 'old.dll')
'old' | Set-Content (Join-Path $AppDir 'Agent\FeeSyncer.Agent.exe')
'old' | Set-Content (Join-Path $AppDir 'Tray\FeeSyncer.Tray.exe')
'old' | Set-Content (Join-Path $AppDir 'Console\FeeSyncer.Console.exe')
sc.exe create FeeSyncer.Sms binPath= "`"$AppDir\FeeSyncer.Sms.exe`"" start= demand | Out-Null
sc.exe create FeeSyncer.Agent binPath= "`"$AppDir\Agent\FeeSyncer.Agent.exe`"" start= demand | Out-Null

Invoke-Setup 'migrate'
Assert-VersionedLayout 'migrate'
foreach ($leftover in 'FeeSyncer.Sms.exe', 'old.dll', 'Agent', 'Tray', 'Console') {
    Assert (-not (Test-Path (Join-Path $AppDir $leftover))) "migrate : old flat item '$leftover' removed from the app root"
}
Assert (Test-Path (Join-Path $AppDir 'current\Tray\FeeSyncer.Tray.exe')) 'migrate : Tray present in the new layout'

Write-Host '== cleanup'
$unins = Get-ChildItem $AppDir -Filter 'unins*.exe' | Select-Object -First 1
if ($unins) { $c = Start-Process $unins.FullName -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -PassThru; [void]$c.WaitForExit(120000) }
Remove-Leftovers
Write-Host 'Installer layout smoke test passed.'
# Every assertion above throws on failure; clear a stale native exit code (cleanup rmdir/sc.exe) so CI sees success.
exit 0
