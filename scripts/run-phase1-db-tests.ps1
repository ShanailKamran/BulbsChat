$ErrorActionPreference = "Stop"

$container = if ($env:POSTGRES_CONTAINER) { $env:POSTGRES_CONTAINER } else { "bulbschat-postgres" }
$dbUser    = if ($env:POSTGRES_USER)      { $env:POSTGRES_USER }      else { "bulbschat_admin" }
$dbName    = if ($env:POSTGRES_DB)        { $env:POSTGRES_DB }        else { "bulbschat" }

Write-Host "==> Waiting for PostgreSQL container ($container) to be ready..."
$ready = $false
for ($i = 0; $i -lt 30; $i++) {
    docker exec $container pg_isready -U $dbUser -d $dbName | Out-Null
    if ($LASTEXITCODE -eq 0) {
        $ready = $true
        break
    }
    Start-Sleep -Seconds 1
}

if (-not $ready) {
    throw "PostgreSQL container '$container' did not become ready in time. Did you run 'docker compose up -d'?"
}

Write-Host "==> Running Phase 1 Advanced Queries (db/06_advanced_queries.sql)..."
docker exec -i $container psql -v ON_ERROR_STOP=1 -U $dbUser -d $dbName -f /workspace/db/06_advanced_queries.sql
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "==> Running Phase 1 Automated Success & Failure Tests (db/tests/01_run_all_tests.sql)..."
docker exec -i $container psql -v ON_ERROR_STOP=1 -U $dbUser -d $dbName -f /workspace/db/tests/01_run_all_tests.sql
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "==> Phase 1 database verification complete."
