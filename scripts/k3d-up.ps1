# One-line Kubernetes start on a local k3d cluster: .\scripts\k3d-up.ps1
# Grafana -> http://localhost:3301, Simulator -> http://localhost:5081
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
$cluster = 'smart-factory'

foreach ($tool in 'docker', 'k3d', 'kubectl') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool is required (winget install k3d.k3d Kubernetes.kubectl)" }
}

function Invoke-Checked([scriptblock]$Command) {
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "Failed: $Command" }
}

& "$root\init.ps1" -EnvOnly

if (-not (k3d cluster list -o json | ConvertFrom-Json | Where-Object name -eq $cluster)) {
    Invoke-Checked { k3d cluster create $cluster --agents 1 -p '3301:30300@server:0' -p '5081:30580@server:0' --wait }
}
Invoke-Checked { kubectl config use-context "k3d-$cluster" }

foreach ($project in 'Simulator', 'Ingest', 'Analyzer') {
    $image = "smart-factory/$($project.ToLower()):dev"
    Invoke-Checked { docker build --build-arg PROJECT=$project -t $image . }
    Invoke-Checked { k3d image import $image -c $cluster }
}

# Secret from .env; nothing secret is stored in the manifests.
$keys = 'MSSQL_SA_PASSWORD', 'GRAFANA_ADMIN_PASSWORD', 'LINE_CHANNEL_ACCESS_TOKEN', 'LINE_TO'
$literals = Get-Content .env | Where-Object { $_ -match '^([A-Z_]+)=(.+)$' -and $keys -contains $Matches[1] } |
    ForEach-Object { "--from-literal=$_" }
Invoke-Checked { kubectl apply -f deploy/k8s/namespace.yaml }
Invoke-Checked { kubectl -n smart-factory create secret generic factory-secrets @literals --dry-run=client -o yaml | kubectl apply -f - }

Invoke-Checked { kubectl apply -k deploy }
# Restart app pods so freshly imported :dev images are picked up on re-runs.
Invoke-Checked { kubectl -n smart-factory rollout restart deployment/simulator deployment/analyzer statefulset/ingest }
Invoke-Checked { kubectl -n smart-factory wait --for=condition=Ready pod --all --timeout=300s }

kubectl -n smart-factory get pods
Write-Host ''
Write-Host 'Grafana    http://localhost:3301'
Write-Host 'Simulator  http://localhost:5081/machines'
