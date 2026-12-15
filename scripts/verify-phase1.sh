#!/usr/bin/env bash
set -euo pipefail

export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"

cd "/mnt/c/Users/Tech Mehal/Desktop/ADB_project"

echo "=== Tool Versions ==="
dotnet --version
docker compose version

cp -n .env.example .env 2>/dev/null || true

echo "=== Starting PostgreSQL 17 ==="
docker compose up -d

echo "=== Running Phase 1 SQL Verification ==="
bash scripts/run-phase1-db-tests.sh
