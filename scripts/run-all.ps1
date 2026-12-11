<#
.SYNOPSIS
    Builds every project in FaceVerify.slnx, runs all test projects, then starts the API
    and exercises it with the smoke test and the load generator.

.DESCRIPTION
    End-to-end local runner:

      1. dotnet build  FaceVerify.slnx  (Core, Infrastructure, Api, Client, Tests, Api.Tests, Client.Tests, LoadTest)
      2. dotnet test   FaceVerify.slnx  (unit + API contract + client integration projects)
      3. start FaceVerify.Api in Development (InMemory storage + mock engine)
      4. scripts/smoke.ps1              (enroll, verify, liveness, auth, metrics)
      5. FaceVerify.LoadTest            (verify, liveness, mixed)

    The API is stopped in a finally block unless -KeepApiRunning is supplied. If an API is
    already healthy on the target URL it is reused and left untouched. Start the web client
    separately with scripts/run-client.ps1.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts/run-all.ps1

.EXAMPLE
    scripts/run-all.cmd -Configuration Debug -LoadConcurrency 100 -LoadDurationSeconds 10

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts/run-all.ps1 -SkipLoadTest -SkipSmoke
#>
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [string]$BaseUrl = "http://127.0.0.1:5080",
    [string]$AdminKey = "dev-admin-key-change-me",

    [switch]$SkipTests,
    [switch]$SkipSmoke,
    [switch]$SkipLoadTest,

    [int]$LoadConcurrency = 50,
    [int]$LoadDurationSeconds = 5,
    [int]$LoadWarmupSeconds = 1,

    [ValidateSet("verify", "liveness", "mixed")]
    [string[]]$LoadModes = @("verify", "liveness", "mixed"),

    [switch]$KeepApiRunning
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$scriptRoot = $PSScriptRoot
$root = Split-Path -Parent $scriptRoot
$solution = Join-Path $root "FaceVerify.slnx"
$apiProject = Join-Path $root "src/FaceVerify.Api"
$loadTestProject = Join-Path $root "tools/FaceVerify.LoadTest"
$smokeScript = Join-Path $scriptRoot "smoke.ps1"

$logDir = Join-Path $env:TEMP "faceverify-runall"
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
$apiOutLog = Join-Path $logDir "api.out.log"
$apiErrLog = Join-Path $logDir "api.err.log"

$apiProcess = $null
$startedApi = $false
$exitCode = 0
$overall = [Diagnostics.Stopwatch]::StartNew()

function Write-Section {
    param([string]$Text)
    Write-Host ""
    Write-Host "==> $Text" -ForegroundColor Cyan
}

function Invoke-Checked {
    param(
        [string]$Label,
        [scriptblock]$Action
    )

    Write-Section $Label
    $watch = [Diagnostics.Stopwatch]::StartNew()
    & $Action
    if ($LASTEXITCODE -ne 0) {
        throw "$Label failed (exit code $LASTEXITCODE)."
    }

    $watch.Stop()
    Write-Host ("    ok ({0:N1}s)" -f $watch.Elapsed.TotalSeconds) -ForegroundColor DarkGray
}

function Wait-ForHealth {
    param(
        [string]$Url,
        [int]$TimeoutSeconds = 60
    )

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $response = Invoke-WebRequest -Uri "$Url/health/live" -UseBasicParsing -TimeoutSec 2
            if ($response.StatusCode -eq 200) {
                return $true
            }
        }
        catch {
            # Not listening yet.
        }

        Start-Sleep -Milliseconds 500
    }

    return $false
}

function Stop-ApiProcess {
    param([System.Diagnostics.Process]$Process)

    if ($null -eq $Process) {
        return
    }

    try {
        if (-not $Process.HasExited) {
            # dotnet run spawns the app as a child, so kill the whole tree.
            taskkill /PID $Process.Id /T /F 2>$null | Out-Null
        }
    }
    catch {
        Write-Warning "Could not stop the API process tree: $_"
    }
}

try {
    Write-Host "FaceVerify full run" -ForegroundColor Green
    Write-Host "  solution : $solution"
    Write-Host "  config   : $Configuration"
    Write-Host "  api      : $BaseUrl"

    Invoke-Checked "Build all projects ($Configuration)" {
        dotnet build $solution -c $Configuration -v minimal
    }

    if (-not $SkipTests) {
        Invoke-Checked "Run all test projects ($Configuration)" {
            dotnet test $solution -c $Configuration -v minimal --no-build
        }
    }
    else {
        Write-Host ""
        Write-Host "Skipping tests (-SkipTests)." -ForegroundColor DarkYellow
    }

    if (Wait-ForHealth -Url $BaseUrl -TimeoutSeconds 2) {
        Write-Host ""
        Write-Host "Reusing the API already listening on $BaseUrl (it will not be stopped)." -ForegroundColor DarkYellow
    }
    else {
        Write-Section "Start FaceVerify.Api ($Configuration, Development)"

        Remove-Item $apiOutLog, $apiErrLog -ErrorAction SilentlyContinue
        $previousEnvironment = $env:ASPNETCORE_ENVIRONMENT
        $previousAdminKey = $env:Security__AdminKey

        try {
            $env:ASPNETCORE_ENVIRONMENT = "Development"
            $env:Security__AdminKey = $AdminKey
            $apiProcess = Start-Process -FilePath "dotnet" `
                -ArgumentList @(
                    "run", "-c", $Configuration,
                    "--project", $apiProject,
                    "--no-build",
                    "--urls", $BaseUrl
                ) `
                -WorkingDirectory $root `
                -PassThru `
                -RedirectStandardOutput $apiOutLog `
                -RedirectStandardError $apiErrLog
        }
        finally {
            $env:ASPNETCORE_ENVIRONMENT = $previousEnvironment
            $env:Security__AdminKey = $previousAdminKey
        }

        $startedApi = $true

        if (-not (Wait-ForHealth -Url $BaseUrl -TimeoutSeconds 60)) {
            throw "The API did not become healthy on $BaseUrl within 60s. " +
                "The port may already be in use; see $apiOutLog and $apiErrLog."
        }

        Write-Host "    ok - health/live is ready" -ForegroundColor DarkGray
    }

    if (-not $SkipSmoke) {
        if (Test-Path $smokeScript) {
            Write-Section "Smoke test"
            & $smokeScript -BaseUrl $BaseUrl -AdminKey $AdminKey
            Write-Host "    ok" -ForegroundColor DarkGray
        }
        else {
            Write-Warning "Smoke script not found at $smokeScript."
        }
    }
    else {
        Write-Host ""
        Write-Host "Skipping smoke test (-SkipSmoke)." -ForegroundColor DarkYellow
    }

    if (-not $SkipLoadTest) {
        foreach ($mode in $LoadModes) {
            Invoke-Checked "Load test: $mode ($LoadConcurrency workers, ${LoadDurationSeconds}s)" {
                $loadArgs = @(
                    "run", "-c", $Configuration,
                    "--project", $loadTestProject,
                    "--no-build",
                    "--",
                    "--url", $BaseUrl,
                    "--admin-key", $AdminKey,
                    "--concurrency", $LoadConcurrency,
                    "--duration", $LoadDurationSeconds,
                    "--warmup", $LoadWarmupSeconds,
                    "--mode", $mode
                )
                & dotnet @loadArgs
            }
        }
    }
    else {
        Write-Host ""
        Write-Host "Skipping load test (-SkipLoadTest)." -ForegroundColor DarkYellow
    }

    $overall.Stop()
    Write-Host ""
    Write-Host ("All projects built and exercised successfully in {0:N1}s." -f $overall.Elapsed.TotalSeconds) `
        -ForegroundColor Green
}
catch {
    $overall.Stop()
    $exitCode = 1

    Write-Host ""
    Write-Host "RUN FAILED: $_" -ForegroundColor Red

    if ($startedApi) {
        Write-Host ""
        Write-Host "--- API output (tail) ---" -ForegroundColor Yellow
        Get-Content $apiOutLog -Tail 30 -ErrorAction SilentlyContinue
        Write-Host "--- API stderr (tail) ---" -ForegroundColor Yellow
        Get-Content $apiErrLog -Tail 30 -ErrorAction SilentlyContinue
    }
}
finally {
    if ($startedApi) {
        if ($KeepApiRunning) {
            $apiPid = if ($null -ne $apiProcess) { $apiProcess.Id } else { "unknown" }
            Write-Host ""
            Write-Host "Leaving the API running (pid $apiPid)." -ForegroundColor DarkYellow
        }
        else {
            Stop-ApiProcess -Process $apiProcess
            Start-Sleep -Milliseconds 500
            Write-Host "API stopped." -ForegroundColor DarkGray
        }
    }
}

exit $exitCode
