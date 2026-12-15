#!/usr/bin/env bash
set -euo pipefail

export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.dotnet:$HOME/.dotnet/tools:$PATH"

ROOT="/mnt/c/Users/Tech Mehal/Desktop/ADB_project"
cd "$ROOT"

mkdir -p evidence/phase3

echo "=== [1/5] Building & Running BulbsChat.Generator (600,000+ rows, Zipf skew, seed=79) ==="
dotnet build generator/BulbsChat.Generator/BulbsChat.Generator.csproj -c Release
dotnet run --project generator/BulbsChat.Generator/BulbsChat.Generator.csproj -c Release --no-build -- --seed 79 \
  | tee evidence/phase3/01_generator_summary.txt

echo "=== [2/5] Running 5 Query Classes Before & After Tuning (EXPLAIN ANALYZE) ==="
docker exec -i bulbschat-postgres psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat \
  -f /workspace/db/phase3/01_queries_before_after.sql \
  > evidence/phase3/02_queries_before_after.txt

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

echo "=== ALL PHASE 3 SCRIPTS COMPLETED! Evidence saved in evidence/phase3/ ==="
ls -lh evidence/phase3/
