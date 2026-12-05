$ErrorActionPreference = "Stop"

$containerName = "cloudstorage-postgres-metrics-tests"
$existing = docker ps -a --filter "name=^/$containerName$" --format "{{.Names}}"
if ($existing -eq $containerName) {
    docker rm -f $containerName | Out-Null
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
