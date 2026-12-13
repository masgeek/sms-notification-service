#!/usr/bin/env pwsh
# Publish all projects to build/ subdirectories.
# Usage:
#   ./publish.ps1              # Publish all projects
#   ./publish.ps1 -Clean       # Remove bin/obj/build folders before building
#   ./publish.ps1 -SelfContained false  # Framework-dependent (smaller, needs .NET runtime on target)

param(
    [switch]$Clean,
    [string]$SelfContained = "true"
)

$ErrorActionPreference = "Stop"

$servicePublish = "build\service"
$agentPublish = "build\agent"
$trayPublish = "build\tray"
$consolePublish = "build\console"
$updaterPublish = "build\updater"
$launcherPublish = "build\launcher"
$runtime = "win-x64"
$configuration = "Release"

if ($Clean) {
    Write-Host "Cleaning intermediate output..." -ForegroundColor Yellow
        Remove-Item -Recurse -Force "src/Sms/bin/Release", "src/Sms/obj/Release", "src/Agent/bin/Release", "src/Agent/obj/Release" -ErrorAction SilentlyContinue
        Remove-Item -Recurse -Force "src/Tray/bin/Release", "src/Tray/obj/Release" -ErrorAction SilentlyContinue
        Remove-Item -Recurse -Force "src/Console/bin/Release", "src/Console/obj/Release" -ErrorAction SilentlyContinue
    #Remove-Item -Recurse -Force "build" -ErrorAction SilentlyContinue
}

$scFlag = if ($SelfContained -eq "true") { "--self-contained" } else { "--no-self-contained" }

Write-Host "Publishing FeeSyncer.Sms..." -ForegroundColor Cyan
dotnet publish src/Sms/FeeSyncer.Sms.csproj -c $configuration -r $runtime $scFlag -o $servicePublish

Write-Host "Publishing FeeSyncer.Agent..." -ForegroundColor Cyan
dotnet publish src/Agent/FeeSyncer.Agent.csproj -c $configuration -r $runtime $scFlag -o $agentPublish

Write-Host "Publishing FeeSyncer.Tray..." -ForegroundColor Cyan
dotnet publish src/Tray/FeeSyncer.Tray.csproj -c $configuration -r $runtime $scFlag -o $trayPublish

Write-Host "Publishing FeeSyncer.Console..." -ForegroundColor Cyan
dotnet publish src/Console/FeeSyncer.Console.csproj -c $configuration -r $runtime $scFlag -o $consolePublish

Write-Host "Publishing FeeSyncer.Updater..." -ForegroundColor Cyan
dotnet publish src/Updater/FeeSyncer.Updater.csproj -c $configuration -r $runtime $scFlag -o $updaterPublish

Write-Host "Publishing FeeSyncer.TrayLauncher (self-contained, trimmed; shared by both flavors)..." -ForegroundColor Cyan
dotnet publish src/TrayLauncher/FeeSyncer.TrayLauncher.csproj -c $configuration -r $runtime --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true -o $launcherPublish

Write-Host "`nDone. Output:" -ForegroundColor Green
Write-Host "  build\service\    -> FeeSyncer.Sms.exe"
Write-Host "  build\agent\      -> FeeSyncer.Agent.exe"
Write-Host "  build\tray\       -> FeeSyncer.Tray.exe"
Write-Host "  build\console\    -> FeeSyncer.Console.exe"
Write-Host "  build\updater\    -> FeeSyncer.Updater.exe"
Write-Host "  build\launcher\   -> FeeSyncer.TrayLauncher.exe"
