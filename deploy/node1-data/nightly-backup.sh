#!/usr/bin/env bash
# =============================================================================
# BulbsChat – Nightly Backup Script on Node 1 (aurora @ 192.168.100.100)
# Writes logical pg_dump + physical pg_basebackup + mongodump to Drive 2
# (/mnt/data/bulbschat/backups) with 7-day retention.
# =============================================================================
set -euo pipefail

BACKUP_ROOT="/mnt/data/bulbschat/backups"
STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
TARGET_DIR="$BACKUP_ROOT/$STAMP"
DB_USER="${POSTGRES_USER:-bulbschat_admin}"
DB_NAME="${POSTGRES_DB:-bulbschat}"

mkdir -p "$TARGET_DIR"

echo "[$STAMP] Starting BulbsChat nightly backup to $TARGET_DIR..."

# 1. Logical dump (pg_dump custom format)
docker exec bulbschat-pg-primary pg_dump -U "$DB_USER" -d "$DB_NAME" -Fc \
  > "$TARGET_DIR/bulbschat_${STAMP}.dump"

# 2. Physical basebackup with streamed WAL
docker exec bulbschat-pg-primary sh -c "rm -rf /tmp/nightly_bb && mkdir -p /tmp/nightly_bb && pg_basebackup -U $DB_USER -D /tmp/nightly_bb -Ft -z -X stream --checkpoint=fast"
docker cp bulbschat-pg-primary:/tmp/nightly_bb/. "$TARGET_DIR/"
docker exec bulbschat-pg-primary rm -rf /tmp/nightly_bb

# 3. MongoDB archive dump
docker exec bulbschat-mongo-primary mongodump --archive --gzip \
  > "$TARGET_DIR/mongo_${STAMP}.archive.gz"

# 4. Prune backups older than 7 days
find "$BACKUP_ROOT" -maxdepth 1 -mindepth 1 -type d -mtime +7 -exec rm -rf {} +

echo "[$STAMP] Backup complete! Size: $(du -sh "$TARGET_DIR" | awk '{print $1}')"
