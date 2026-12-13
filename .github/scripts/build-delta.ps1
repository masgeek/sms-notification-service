<#
Builds a file-level delta zip that turns an installed payload into the next one.

  build-delta.ps1 -Old <old payload zip> -New <new payload zip> -From <old version> -To <new version> -Out <delta zip>

The zip holds delta.json (every file of the NEW payload with its SHA-256 and size) and files/<path> for each file that is
new or changed. The Updater copies the installed version, overlays files/, checks every listed hash and deletes anything
not listed, so the result is byte-identical to the full payload. A delta is optional: callers treat a failure as "no delta".
#>
param(
    [Parameter(Mandatory)] [string] $Old,
    [Parameter(Mandatory)] [string] $New,
    [Parameter(Mandatory)] [string] $From,
    [Parameter(Mandatory)] [string] $To,
    [Parameter(Mandatory)] [string] $Out
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$work = Join-Path ([IO.Path]::GetTempPath()) ("delta-" + [Guid]::NewGuid().ToString('N'))
$oldDir = Join-Path $work 'old'
$newDir = Join-Path $work 'new'
$stage = Join-Path $work 'stage'
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($Old, $oldDir)
    [IO.Compression.ZipFile]::ExtractToDirectory($New, $newDir)
    New-Item -ItemType Directory -Path (Join-Path $stage 'files') | Out-Null

    $newRoot = (Resolve-Path $newDir).Path.TrimEnd('\') + '\'
    $oldRoot = (Resolve-Path $oldDir).Path.TrimEnd('\') + '\'
    $entries = @()
    $carried = 0
    foreach ($file in Get-ChildItem -Path $newDir -Recurse -File) {
        $relative = $file.FullName.Substring($newRoot.Length).Replace('\', '/')
        $hash = (Get-FileHash -Algorithm SHA256 -Path $file.FullName).Hash
        $entries += [ordered]@{ path = $relative; sha256 = $hash; size = $file.Length }

        $oldFile = Join-Path $oldRoot ($relative.Replace('/', '\'))
        $same = (Test-Path -LiteralPath $oldFile -PathType Leaf) -and
            ((Get-FileHash -Algorithm SHA256 -Path $oldFile).Hash -eq $hash)
        if (-not $same) {
            $target = Join-Path (Join-Path $stage 'files') ($relative.Replace('/', '\'))
            New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $target
            $carried++
        }
    }

    $manifest = [ordered]@{ from = $From; to = $To; files = $entries } | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText((Join-Path $stage 'delta.json'), $manifest, (New-Object Text.UTF8Encoding($false)))

    if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Force }
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $Out, [IO.Compression.CompressionLevel]::Optimal, $false)
    $size = (Get-Item -LiteralPath $Out).Length
    Write-Host "Delta $From -> $To : $carried of $($entries.Count) files carried, $([math]::Round($size / 1MB, 2)) MB"
}
finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
