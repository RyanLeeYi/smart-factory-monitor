# One-line start: .\init.ps1
# Creates .env with random passwords on first run, then builds and starts the whole stack.
# -EnvOnly only creates .env (used by scripts/k3d-up.ps1).
param([switch]$EnvOnly)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

function New-Password {
    # MSSQL needs upper, lower, digit and symbol. Avoid characters that break connection strings or .env parsing.
    $sets = 'ABCDEFGHJKLMNPQRSTUVWXYZ', 'abcdefghijkmnopqrstuvwxyz', '23456789', '-_.!'
    $chars = foreach ($set in $sets) { 1..6 | ForEach-Object { $set[[Security.Cryptography.RandomNumberGenerator]::GetInt32($set.Length)] } }
    -join ($chars | Sort-Object { [Security.Cryptography.RandomNumberGenerator]::GetInt32([int]::MaxValue) })
}

if (-not (Test-Path .env)) {
    (Get-Content .env.example) `
        -replace '^MSSQL_SA_PASSWORD=$', "MSSQL_SA_PASSWORD=$(New-Password)" `
        -replace '^GRAFANA_ADMIN_PASSWORD=$', "GRAFANA_ADMIN_PASSWORD=$(New-Password)" |
        Set-Content .env -Encoding utf8NoBOM
    Write-Host 'Created .env with generated passwords.'
}
if ($EnvOnly) { return }

foreach ($tool in 'docker') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool is required" }
}
docker info --format '{{.ServerVersion}}' *> $null
if ($LASTEXITCODE -ne 0) { throw 'Docker engine is not running. Start Docker Desktop first.' }

docker compose up -d --build
if ($LASTEXITCODE -ne 0) { throw 'docker compose failed' }

Write-Host ''
Write-Host 'Grafana    http://localhost:3300  (anonymous view; admin password in .env)'
Write-Host 'Simulator  http://localhost:5080/machines'
Write-Host 'Inject     Invoke-RestMethod -Method Post http://localhost:5080/faults -ContentType application/json -Body ''{"machineId":"ETCH-01","type":"VibrationSpike","durationSeconds":60}'''
