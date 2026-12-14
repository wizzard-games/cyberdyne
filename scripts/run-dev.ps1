<#
.SYNOPSIS
Runs an isolated local Cyberdyne dev instance without touching the main MCP server (port 9003) or system tray.

.DESCRIPTION
Starts Cyberdyne from the repo on an alternate port (default 9445) with --no-tray and an
isolated temporary CYBERDYNE_DATA_ROOT so humans and AI agents can test UI/API/MCP changes while
the main installed Cyberdyne MCP server keeps running uninterrupted.
#>
[CmdletBinding()]
param(
    [int]$Port = 9445,
    [switch]$UseLiveData,
    [switch]$Watch,
    [string]$DataRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$url = "http://localhost:$Port"

if ($UseLiveData) {
    # Same data root as the installed tool: CYBERDYNE_DATA_ROOT, else %LOCALAPPDATA%\Cyberdyne.
    $resolvedDataRoot = if (-not [string]::IsNullOrWhiteSpace($env:CYBERDYNE_DATA_ROOT)) {
        $env:CYBERDYNE_DATA_ROOT
    }
    else {
        Join-Path $env:LOCALAPPDATA 'Cyberdyne'
    }
}
elseif (-not [string]::IsNullOrWhiteSpace($DataRoot)) {
    $resolvedDataRoot = $DataRoot
}
else {
    $resolvedDataRoot = Join-Path $repoRoot '.tmpdata-dev'
    New-Item -ItemType Directory -Force -Path $resolvedDataRoot | Out-Null
}

$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:CYBERDYNE_BASE_URL = $url
$env:CYBERDYNE_DATA_ROOT = $resolvedDataRoot
$env:CYBERDYNE_NO_TRAY = '1'

Write-Host "Starting isolated Cyberdyne dev instance:" -ForegroundColor Cyan
Write-Host "  URL:       $url"
Write-Host "  Data root: $resolvedDataRoot"
Write-Host "  Tray:      disabled (CYBERDYNE_NO_TRAY=1)"
Write-Host ""

Push-Location $repoRoot
try {
    if ($Watch) {
        dotnet watch run --no-launch-profile -- --urls $url
    }
    else {
        dotnet run --no-launch-profile -- --urls $url
    }
}
finally {
    Pop-Location
}
