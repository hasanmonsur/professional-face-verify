<#
.SYNOPSIS
    Starts the FaceVerify Razor Pages client against a running API.

.DESCRIPTION
    Resolves a tenant API key - either the one you pass with -ApiKey, or a new tenant created
    with the admin key - exports the connection settings to the client process, and runs the
    client in the foreground. Uploads are relayed to the API; the tenant key never reaches the
    browser.

    The API must already be running. Start it with:

        powershell -ExecutionPolicy Bypass -File scripts/run-all.ps1 -KeepApiRunning

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts/run-client.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts/run-client.ps1 `
        -ApiBaseUrl https://faceverify.internal -ApiKey $env:FACEVERIFY_API_KEY -Environment Production -NoDevHeaders
#>
[CmdletBinding()]
param(
    [string]$ApiBaseUrl = "http://127.0.0.1:5080",
    [string]$ClientUrl = "http://127.0.0.1:5090",

    # Optional: reuse an existing tenant key. When empty, a tenant is created with -AdminKey.
    [string]$ApiKey = "",
    [string]$AdminKey = "dev-admin-key-change-me",
    [string]$TenantName = "client-demo",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",

    [ValidateSet("Development", "Staging", "Production")]
    [string]$Environment = "Development",

    # Development only: enables the X-Dev-* mock engine controls in the UI.
    [switch]$NoDevHeaders
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$clientProject = Join-Path $root "src/FaceVerify.Client"

try {
    $health = Invoke-RestMethod -Uri "$ApiBaseUrl/health/live" -TimeoutSec 3
}
catch {
    throw "The FaceVerify API is not reachable at $ApiBaseUrl. Start it first: " +
        "powershell -ExecutionPolicy Bypass -File scripts/run-all.ps1 -KeepApiRunning"
}

if ($health.status -ne "live") {
    throw "The API at $ApiBaseUrl is not healthy (status '$($health.status)')."
}

if ([string]::IsNullOrWhiteSpace($ApiKey)) {
    try {
        $tenant = Invoke-RestMethod -Method Post -Uri "$ApiBaseUrl/v1/admin/tenants" `
            -Headers @{ "X-Admin-Key" = $AdminKey } `
            -ContentType "application/json" `
            -Body (@{ name = $TenantName } | ConvertTo-Json -Compress)
    }
    catch {
        throw "Could not create a tenant with the admin key. Pass -ApiKey or a valid -AdminKey. $_"
    }

    $ApiKey = $tenant.apiKey
    Write-Host "Created tenant '$TenantName'." -ForegroundColor DarkGray
}

$masked = if ($ApiKey.Length -le 20) { "****" } else { $ApiKey.Substring(0, 20) + "..." }

$previous = @{}
foreach ($name in @(
    "ASPNETCORE_ENVIRONMENT",
    "FaceVerifyApi__ApiKey",
    "FaceVerifyApi__BaseUrl",
    "FaceVerifyApi__EnableDevHeaders",
    "FaceVerifyApi__DefaultDevPersona")) {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name, "Process")
}

try {
    $env:ASPNETCORE_ENVIRONMENT = $Environment
    $env:FaceVerifyApi__ApiKey = $ApiKey
    $env:FaceVerifyApi__BaseUrl = $ApiBaseUrl
    $env:FaceVerifyApi__EnableDevHeaders = if ($NoDevHeaders) { "false" } else { "true" }

    Write-Host "FaceVerify client" -ForegroundColor Green
    Write-Host "  ui        : $ClientUrl"
    Write-Host "  api       : $ApiBaseUrl"
    Write-Host "  tenant key: $masked"
    Write-Host "  env       : $Environment"
    Write-Host ""

    dotnet run -c $Configuration --project $clientProject --no-launch-profile --urls $ClientUrl
}
finally {
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name], "Process")
    }
}
