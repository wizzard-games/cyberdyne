<#
.SYNOPSIS
Tests, packs, installs/updates the global `cyberdyne` .NET tool from a local folder, and restarts the main tray instance.

.DESCRIPTION
Promotes the current repo state into the globally installed `WizzardGames.Cyberdyne` (%USERPROFILE%\.dotnet\tools\cyberdyne.exe)
so the main always-on MCP + tray server runs outside `bin/Debug` and never locks repo build outputs.
Uses an isolated local NuGet.config so corporate NuGet package source mapping does not block installation.
#>
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$NoStart,
    [string]$DataRoot,
    [string]$BaseUrl = 'http://localhost:9003'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$resolvedDataRoot = if ([string]::IsNullOrWhiteSpace($DataRoot)) {
    if (-not [string]::IsNullOrWhiteSpace($env:CYBERDYNE_DATA_ROOT)) {
        $env:CYBERDYNE_DATA_ROOT
    } else {
        Join-Path $env:LOCALAPPDATA 'Cyberdyne'
    }
} else {
    $DataRoot
}

$feedDir = Join-Path $env:LOCALAPPDATA 'Cyberdyne\nupkg'
$nugetConfig = Join-Path $env:LOCALAPPDATA 'Cyberdyne\local-tool.nuget.config'
$version = "0.1.0-local.$(Get-Date -Format 'yyyyMMddHHmmss')"

Push-Location $repoRoot
try {
    if (-not $SkipTests) {
        Write-Host "==> Running Cyberdyne test suite..." -ForegroundColor Cyan
        dotnet test Cyberdyne.Tests/Cyberdyne.Tests.csproj
        if ($LASTEXITCODE -ne 0) {
            throw "Tests failed (exit code $LASTEXITCODE). Aborting deploy."
        }
    }

    New-Item -ItemType Directory -Force -Path $feedDir | Out-Null

    # Keep only the most recent local packages so the feed stays tidy.
    Get-ChildItem -Path $feedDir -Filter 'WizzardGames.Cyberdyne.*.nupkg' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending |
        Select-Object -Skip 2 |
        Remove-Item -Force -ErrorAction SilentlyContinue

    # Pack copies the whole publish folder into the tool package, and publish does not remove files a
    # previous build left there. A stale dll (for example an older SQLitePCLRaw) then ships next to a
    # deps.json that names a newer one, and the installed tool fails at run time. Start from an empty folder.
    Get-ChildItem -Path (Join-Path $repoRoot 'bin\Release') -Directory -ErrorAction SilentlyContinue |
        ForEach-Object { Join-Path $_.FullName 'publish' } |
        Where-Object { Test-Path $_ } |
        ForEach-Object {
            Write-Host "==> Clearing $_..." -ForegroundColor Cyan
            Remove-Item -Recurse -Force $_
        }

    Write-Host "==> Packing WizzardGames.Cyberdyne ($version) to $feedDir..." -ForegroundColor Cyan
    dotnet pack Cyberdyne.csproj -c Release -o $feedDir -p:Version=$version
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet pack failed (exit code $LASTEXITCODE)."
    }

    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="cyberdyne-local" value="$feedDir" />
  </packageSources>
</configuration>
"@ | Set-Content -Path $nugetConfig -Encoding UTF8

    # Stop any running global-tool Cyberdyne instance so dotnet tool update can overwrite the binary.
    $toolsDir = Join-Path $env:USERPROFILE '.dotnet\tools'
    $running = Get-Process -Name 'cyberdyne' -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($toolsDir, [StringComparison]::OrdinalIgnoreCase) } catch { $false }
    }
    if ($running) {
        Write-Host "==> Stopping running global cyberdyne tool..." -ForegroundColor Cyan
        $running | Stop-Process -Force
        Start-Sleep -Milliseconds 600
    }

    Write-Host "==> Installing/updating global tool WizzardGames.Cyberdyne ($version)..." -ForegroundColor Cyan
    $installedList = dotnet tool list -g
    $alreadyInstalled = ($installedList | Select-String -Pattern '^\s*cyberdyne\.tool\s' -Quiet)

    if ($alreadyInstalled) {
        dotnet tool update -g WizzardGames.Cyberdyne --configfile $nugetConfig --version $version
    }
    else {
        dotnet tool install -g WizzardGames.Cyberdyne --configfile $nugetConfig --version $version
    }

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet tool install/update failed (exit code $LASTEXITCODE)."
    }

    if ($NoStart) {
        Write-Host "Deployed WizzardGames.Cyberdyne $version (not started due to -NoStart)." -ForegroundColor Green
        return
    }

    $toolExe = Join-Path $toolsDir 'cyberdyne.exe'
    if (-not (Test-Path $toolExe)) {
        $toolExe = 'cyberdyne'
    }

    Write-Host "==> Starting main Cyberdyne tray instance..." -ForegroundColor Cyan
    $trayArgs = @('tray', '--base-url', $BaseUrl)
    if (-not [string]::IsNullOrWhiteSpace($DataRoot)) {
        $trayArgs += @('--data-root', $DataRoot)
    }
    & $toolExe @trayArgs

    # Wait briefly for the endpoint to come up.
    # PowerShell uses the OS resolver, which does not resolve *.localhost names: probe plain localhost on the same port.
    $baseUri = [Uri]$BaseUrl
    $probeHost = if ($baseUri.Host.EndsWith('.localhost', [StringComparison]::OrdinalIgnoreCase)) { 'localhost' } else { $baseUri.Host }
    $probeUrl = "$($baseUri.Scheme)://${probeHost}:$($baseUri.Port)/"
    $ready = $false
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 500
        try {
            $resp = Invoke-WebRequest -Uri $probeUrl -Method Head -TimeoutSec 2 -SkipHttpErrorCheck -ErrorAction Stop
            if ($resp.StatusCode -ge 200 -and $resp.StatusCode -lt 500) {
                $ready = $true
                break
            }
        }
        catch {
            # Still starting up
        }
    }

    if ($ready) {
        Write-Host "Main Cyberdyne ($version) is running at $BaseUrl (data root: $resolvedDataRoot)." -ForegroundColor Green
    }
    else {
        Write-Warning "Cyberdyne tray was launched, but $probeUrl did not respond within 10s. Check logs under $resolvedDataRoot\logs."
    }
}
finally {
    Pop-Location
}
