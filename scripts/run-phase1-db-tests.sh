#!/usr/bin/env bash
set -euo pipefail

CONTAINER_NAME="${POSTGRES_CONTAINER:-bulbschat-postgres}"
DB_USER="${POSTGRES_USER:-bulbschat_admin}"
DB_NAME="${POSTGRES_DB:-bulbschat}"

echo "==> Waiting for PostgreSQL container ($CONTAINER_NAME) to be ready..."
until docker exec "$CONTAINER_NAME" pg_isready -U "$DB_USER" -d "$DB_NAME" >/dev/null 2>&1; do
  sleep 1
done

echo "==> Running Phase 1 Advanced Queries (db/06_advanced_queries.sql)..."
docker exec -i "$CONTAINER_NAME" psql -v ON_ERROR_STOP=1 -U "$DB_USER" -d "$DB_NAME" -f /workspace/db/06_advanced_queries.sql

echo "==> Running Phase 1 Automated Success & Failure Tests (db/tests/01_run_all_tests.sql)..."
docker exec -i "$CONTAINER_NAME" psql -v ON_ERROR_STOP=1 -U "$DB_USER" -d "$DB_NAME" -f /workspace/db/tests/01_run_all_tests.sql

echo "==> Phase 1 database verification complete."
