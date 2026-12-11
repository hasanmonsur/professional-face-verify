<#
.SYNOPSIS
    Starts only the FaceVerify.Api server (backend) so the web client can be run
    separately against it.

.DESCRIPTION
    Starts FaceVerify.Api in Development (InMemory storage + mock engine) on the given URL,
    with no database or native model required. Leave this running, then in another terminal
    run:

        powershell -ExecutionPolicy Bypass -File scripts/run-client.ps1

    Press Ctrl+C to stop the API. Pass -KeepRunning to leave it up after this script exits.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts/run-server.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts/run-server.ps1 -BaseUrl http://127.0.0.1:5080 -Configuration Release
#>
[CmdletBinding()]
param(
    [string]$BaseUrl = "http://127.0.0.1:5080",
    [string]$AdminKey = "dev-admin-key-change-me",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",

    [switch]$KeepRunning
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$apiProject = Join-Path $root "src/FaceVerify.Api"
$logDir = Join-Path $env:TEMP "faceverify-server"
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$apiOutLog = Join-Path $logDir "api.out.log"
$apiErrLog = Join-Path $logDir "api.err.log"

Remove-Item $apiOutLog, $apiErrLog -ErrorAction SilentlyContinue

$previousEnvironment = $env:ASPNETCORE_ENVIRONMENT
$previousAdminKey = $env:Security__AdminKey
$apiProcess = $null

try {
    $env:ASPNETCORE_ENVIRONMENT = "Development"
    $env:Security__AdminKey = $AdminKey

    Write-Host "FaceVerify API server" -ForegroundColor Green
    Write-Host "  url      : $BaseUrl"
    Write-Host "  admin key: $AdminKey"
    Write-Host "  storage  : InMemory (dev)"
    Write-Host "  engine   : Mock (dev)"
    Write-Host ""

    $apiProcess = Start-Process -FilePath "dotnet" `
        -ArgumentList @(
            "run", "-c", $Configuration,
            "--project", $apiProject,
            "--no-launch-profile",
            "--urls", $BaseUrl
        ) `
        -WorkingDirectory $root `
        -PassThru `
        -RedirectStandardOutput $apiOutLog `
        -RedirectStandardError $apiErrLog

    Write-Host "API process started (pid $($apiProcess.Id)). Press Ctrl+C to stop." -ForegroundColor DarkGray
    Write-Host "Logs: $apiOutLog / $apiErrLog" -ForegroundColor DarkGray

    # Block until the process exits (e.g. user pressed Ctrl+C).
    $apiProcess.WaitForExit()
}
finally {
    $env:ASPNETCORE_ENVIRONMENT = $previousEnvironment
    $env:Security__AdminKey = $previousAdminKey

    if (-not $KeepRunning) {
        if ($null -ne $apiProcess -and -not $apiProcess.HasExited) {
            try {
                taskkill /PID $apiProcess.Id /T /F 2>$null | Out-Null
                Start-Sleep -Milliseconds 750
                Write-Host "API stopped." -ForegroundColor DarkGray
            }
            catch {
                Write-Warning "Could not stop the API process: $_"
            }
        }
    }
    else {
        Write-Host "API left running (pid $($apiProcess.Id))." -ForegroundColor DarkYellow
    }
}
