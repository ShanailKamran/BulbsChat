#!/usr/bin/env bash
set -euo pipefail

export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"

cd "/mnt/c/Users/Tech Mehal/Desktop/ADB_project"

echo "=== Downloading SignalR browser bundle ==="
mkdir -p src/BulbsChat.Web/wwwroot/lib/signal
if [ ! -s src/BulbsChat.Web/wwwroot/lib/signalr/signalr.min.js ]; then
  curl -fsSL "https://cdn.jsdelivr.net/npm/@microsoft/signalr@9.0.6/dist/browser/signalr.min.js" \
    -o /tmp/signalr.min.js
  cp /tmp/signalr.min.js src/BulbsChat.Web/wwwroot/lib/signalr/signalr.min.js
fi

echo "=== Ensuring Identity auxiliary tables exist in PostgreSQL ==="
docker exec -i bulbschat-postgres psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -f /workspace/db/07_identity_tables.sql

echo "=== Restoring, Building, and Testing BulbsChat.sln (.NET 10) ==="
dotnet restore BulbsChat.sln
dotnet build BulbsChat.sln --no-restore
dotnet test BulbsChat.sln --no-build --verbosity normal

echo "=== Live HTTP Health & Auth Page Smoke Test ==="
dotnet run --project src/BulbsChat.Web/BulbsChat.Web.csproj --no-build --urls "http://127.0.0.1:5085" >/tmp/bulbschat-web.log 2>&1 &
WEB_PID=$!
trap 'kill $WEB_PID 2>/dev/null || true' EXIT

for i in $(seq 1 30); do
  if curl -fsS http://127.0.0.1:5085/health >/dev/null 2>&1; then
    break
  fi
  sleep 1
done

HEALTH=$(curl -fsS http://127.0.0.1:5085/health)
echo "HEALTH=$HEALTH"
curl -fsS http://127.0.0.1:5085/Account/Login | grep -q "Sign in to BulbsChat" && echo "LOGIN_PAGE_OK"
curl -fsS http://127.0.0.1:5085/Account/Register | grep -q "Create your BulbsChat account" && echo "REGISTER_PAGE_OK"
echo "=== Phase 2 Build, Integration Tests & Web Smoke Test PASSED ==="
