#!/usr/bin/env bash
set -euo pipefail

ROOT="/mnt/c/Users/Tech Mehal/Desktop/ADB_project"
cd "$ROOT"

mkdir -p evidence/phase3

echo "=== [3/5] Running B-Tree vs Hash, pageinspect & Rejected Index Benchmark ==="
docker exec -i bulbschat-postgres psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat \
  -f /workspace/db/phase3/02_indexing_and_pageinspect.sql \
  > evidence/phase3/03_indexing_pageinspect.txt 2>&1

echo "=== [4/5] Running ACID, Isolation Levels & Real Deadlock Demos ==="
docker exec -i bulbschat-postgres psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat \
  -f /workspace/db/phase3/03_acid_demo.sql \
  > evidence/phase3/04_acid_demo.txt

bash scripts/run-phase3-isolation-deadlock.sh \
  > evidence/phase3/05_isolation_and_deadlock.txt 2>&1

echo "=== [5/5] Running Timed pg_basebackup & Restore Verification ==="
bash scripts/run-phase3-backup-restore.sh \
  > evidence/phase3/06_backup_restore.txt 2>&1

echo "=== PHASE 3 STEPS 3–5 COMPLETE ==="
ls -lh evidence/phase3/
