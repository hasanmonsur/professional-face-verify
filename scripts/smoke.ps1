param(
    [string]$BaseUrl = "http://127.0.0.1:5080",
    [string]$AdminKey = "dev-admin-key-change-me"
)

$ErrorActionPreference = "Stop"
$admin = @{ "X-Admin-Key" = $AdminKey }

$tenant = Invoke-RestMethod -Method Post -Uri "$BaseUrl/v1/admin/tenants" -Headers $admin -ContentType "application/json" -Body '{"name":"smoke-tenant"}'
$key = $tenant.apiKey
Write-Output ("TENANT=" + $tenant.tenantId + " PREFIX=" + $tenant.keyPrefix)

$dir = Join-Path $env:TEMP "faceverify-smoke"
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$png = New-Object byte[] 2048
[byte[]]$sig = 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A
[Array]::Copy($sig, 0, $png, 0, 8)
$png[11] = 13
[Text.Encoding]::ASCII.GetBytes("IHDR").CopyTo($png, 12)
[Array]::Copy([BitConverter]::GetBytes([int]640), 0, $png, 16, 4)
[Array]::Reverse($png, 16, 4)
[Array]::Copy([BitConverter]::GetBytes([int]480), 0, $png, 20, 4)
[Array]::Reverse($png, 20, 4)
$file = Join-Path $dir "face.png"
[IO.File]::WriteAllBytes($file, $png)
Write-Output ("IMG=" + $file)

Write-Output "--- enroll ---"
curl.exe -s -X POST "$BaseUrl/v1/subjects" -H "Authorization: Bearer $key" -H "X-Dev-Face-Key: persona-alpha" -F "externalId=user-1" -F "displayName=Alice" -F "consent=true" -F "consentVersion=v1" -F "image=@$file;type=image/png"
Write-Output ""
Write-Output "--- verify same persona ---"
curl.exe -s -X POST "$BaseUrl/v1/verify" -H "Authorization: Bearer $key" -H "X-Dev-Face-Key: persona-alpha" -F "externalId=user-1" -F "image=@$file;type=image/png"
Write-Output ""
Write-Output "--- verify different persona ---"
curl.exe -s -X POST "$BaseUrl/v1/verify" -H "Authorization: Bearer $key" -H "X-Dev-Face-Key: persona-beta" -F "externalId=user-1" -F "image=@$file;type=image/png"
Write-Output ""
Write-Output "--- get subject ---"
curl.exe -s "$BaseUrl/v1/subjects/user-1" -H "Authorization: Bearer $key"
Write-Output ""
Write-Output "--- liveness spoof ---"
curl.exe -s -X POST "$BaseUrl/v1/liveness" -H "Authorization: Bearer $key" -H "X-Dev-Face-Key: persona-alpha" -H "X-Dev-Liveness: false" -F "image=@$file;type=image/png"
Write-Output ""
Write-Output "--- unauthorized ---"
curl.exe -s -o NUL -w "%{http_code}" "$BaseUrl/v1/subjects/user-1"
Write-Output ""
Write-Output "--- metrics without admin key ---"
curl.exe -s -o NUL -w "%{http_code}" "$BaseUrl/metrics"
Write-Output ""
Write-Output "--- metrics with admin key ---"
curl.exe -s "$BaseUrl/metrics" -H "X-Admin-Key: $AdminKey" | Select-Object -First 5
