#!/usr/bin/env pwsh
<#
.SYNOPSIS
  Local end-to-end test bench for FeeSyncer.Updater (Debug builds only). IITA Internal Use.
.DESCRIPTION
  Builds a throwaway install, a dev-signed update feed and a local web server so the Updater can be watched
  staging, draining, swapping, health-checking and rolling back without real services or the production host.
  Everything lives under .dev-update/ (git-ignored). See docs/silent-auto-updater-dev.md.
.EXAMPLE
  ./scripts/dev-updater.ps1 init
  ./scripts/dev-updater.ps1 publish -Version 2.0.0
  ./scripts/dev-updater.ps1 serve        # terminal 1
  ./scripts/dev-updater.ps1 run          # terminal 2
#>
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('init', 'publish', 'serve', 'run', 'status', 'busy', 'reset')]
    [string]$Action,

    [string]$Version = '2.0.0',
    [long]$Sequence = 0,
    [string]$BadVersion = '',
    [ValidateSet('on', 'off')]
    [string]$Mode = 'on',
    [int]$Port = 8099
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dev = Join-Path $root '.dev-update'
$app = Join-Path $dev 'app'
$state = Join-Path $dev 'state'
$www = Join-Path $dev 'www'
$keyFile = Join-Path $dev 'dev-key.pk8'
$pubFile = Join-Path $dev 'dev-key.pub.b64'
$baseUrl = "http://127.0.0.1:$Port"

function New-PayloadDir([string]$version, [string]$target) {
    # Same shape as one version folder of the installer: service files at the root, then Agent, Tray, Console.
    New-Item -ItemType Directory -Force $target | Out-Null
    Set-Content -Path (Join-Path $target 'version.txt') -Value $version -NoNewline
    foreach ($name in 'Agent', 'Tray', 'Console') {
        $dir = Join-Path $target $name
        New-Item -ItemType Directory -Force $dir | Out-Null
        Set-Content -Path (Join-Path $dir 'version.txt') -Value $version -NoNewline
    }
}

function Get-DevKey {
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve]::CreateFromFriendlyName('nistP256'))
    $ecdsa.ImportPkcs8PrivateKey([IO.File]::ReadAllBytes($keyFile), [ref]$null)
    return $ecdsa
}

function Set-DevEnvironment([string]$bad) {
    $env:FEESYNCER_DEV_STATE_DIR = $state
    $env:FEESYNCER_DEV_UPDATE_KEY = (Get-Content $pubFile -Raw).Trim()
    $env:FEESYNCER_DEV_MANIFEST_URL = "$baseUrl/latest.json"
    $env:FEESYNCER_DEV_TRUST_LOCALHOST = '1'
    $env:FEESYNCER_DEV_LAYOUT = '1'
    $env:FEESYNCER_DEV_FAKE_SERVICES = '1'
    $env:FEESYNCER_DEV_ALLOW_CONTROL = '1'
    if ($bad) { $env:FEESYNCER_DEV_BAD_VERSION = $bad } else { Remove-Item Env:FEESYNCER_DEV_BAD_VERSION -ErrorAction SilentlyContinue }
}

switch ($Action) {
    'init' {
        if (Test-Path $dev) { throw "$dev already exists. Run 'reset' first." }
        New-Item -ItemType Directory -Force $app, $state, $www | Out-Null

        $ecdsa = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve]::CreateFromFriendlyName('nistP256'))
        [IO.File]::WriteAllBytes($keyFile, $ecdsa.ExportPkcs8PrivateKey())
        Set-Content -Path $pubFile -Value ([Convert]::ToBase64String($ecdsa.ExportSubjectPublicKeyInfo())) -NoNewline

        # Installed version 1.0.0 in the versioned layout, current -> versions\1.0.0
        New-PayloadDir '1.0.0' (Join-Path $app 'versions\1.0.0')
        New-Item -ItemType Junction -Path (Join-Path $app 'current') -Target (Join-Path $app 'versions\1.0.0') | Out-Null
        Write-Host "Dev install ready in $app (current -> 1.0.0). Dev key written to $keyFile."
    }

    'publish' {
        if (-not (Test-Path $keyFile)) { throw "Run 'init' first." }
        if ($Sequence -eq 0) { $Sequence = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() }

        $work = Join-Path $dev "payload-$Version"
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
        New-PayloadDir $Version $work

        $versionDir = Join-Path $www $Version
        New-Item -ItemType Directory -Force $versionDir | Out-Null
        $zip = Join-Path $versionDir "FeeSyncer-Payload-$Version.zip"
        Remove-Item $zip -Force -ErrorAction SilentlyContinue
        Compress-Archive -Path (Join-Path $work '*') -DestinationPath $zip
        Remove-Item $work -Recurse -Force

        $artifact = [ordered]@{
            url    = "$baseUrl/$Version/FeeSyncer-Payload-$Version.zip"
            sha256 = (Get-FileHash $zip -Algorithm SHA256).Hash
            size   = (Get-Item $zip).Length
        }
        $now = [DateTimeOffset]::UtcNow
        $manifest = [ordered]@{
            schema    = 2
            sequence  = $Sequence
            issuedAt  = $now.ToString('o')
            expiresAt = $now.AddDays(30).ToString('o')
            channels  = [ordered]@{
                stable = [ordered]@{
                    version     = $Version
                    publishedAt = $now.ToString('o')
                    payloads    = [ordered]@{ selfContained = $artifact; framework = $artifact }
                }
            }
        }
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($manifest | ConvertTo-Json -Depth 8))
        [IO.File]::WriteAllBytes((Join-Path $www 'latest.json'), $bytes)

        $ecdsa = Get-DevKey
        $signature = $ecdsa.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence)
        [IO.File]::WriteAllBytes((Join-Path $www 'latest.json.sig'), $signature)
        Write-Host "Published $Version (sequence $Sequence) to $www"
    }

    'serve' {
        if (-not (Test-Path $www)) { throw "Run 'init' and 'publish' first." }
        $listener = [Net.HttpListener]::new()
        $listener.Prefixes.Add("$baseUrl/")
        $listener.Start()
        Write-Host "Serving $www at $baseUrl/  (Ctrl+C to stop)"
        try {
            while ($listener.IsListening) {
                $context = $listener.GetContext()
                $relative = [Uri]::UnescapeDataString($context.Request.Url.AbsolutePath.TrimStart('/'))
                $path = [IO.Path]::GetFullPath((Join-Path $www $relative))
                if ($path.StartsWith([IO.Path]::GetFullPath($www)) -and (Test-Path $path -PathType Leaf)) {
                    $content = [IO.File]::ReadAllBytes($path)
                    $context.Response.ContentLength64 = $content.Length
                    $context.Response.OutputStream.Write($content, 0, $content.Length)
                    Write-Host "200 /$relative"
                } else {
                    $context.Response.StatusCode = 404
                    Write-Host "404 /$relative"
                }
                $context.Response.Close()
            }
        } finally {
            $listener.Stop()
        }
    }

    'run' {
        if (-not (Test-Path $keyFile)) { throw "Run 'init' first." }
        Set-DevEnvironment $BadVersion
        Write-Host "Starting the Updater against $app (fake services, local feed $baseUrl). Ctrl+C to stop."
        dotnet run --project (Join-Path $root 'src/Updater/FeeSyncer.Updater.csproj') -c Debug -- --app-root $app
    }

    'status' {
        Get-Content (Join-Path $state 'status.json') -ErrorAction SilentlyContinue
        $current = (Get-Item (Join-Path $app 'current') -ErrorAction SilentlyContinue).Target
        Write-Host "current -> $current"
        Write-Host "versions: $((Get-ChildItem (Join-Path $app 'versions') -Directory).Name -join ', ')"
        $quarantine = Join-Path $state 'quarantine.json'
        if (Test-Path $quarantine) { Write-Host "quarantined: $(Get-Content $quarantine -Raw)" }
    }

    'busy' {
        $flag = Join-Path $state 'dev-busy.txt'
        if ($Mode -eq 'on') { Set-Content $flag 'busy'; Write-Host 'Services now report busy.' }
        else { Remove-Item $flag -ErrorAction SilentlyContinue; Write-Host 'Services now report idle.' }
    }

    'reset' {
        Remove-Item $dev -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host 'Removed .dev-update'
    }
}
