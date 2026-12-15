#!/usr/bin/env bash
# =============================================================================
# BulbsChat – Node 1 (aurora @ 192.168.100.100) Bootstrap Script
# Prepares Drive 2 (/mnt/data/bulbschat), starts dual-drive Docker data stack,
# initializes MongoDB replica set (Drive 1 primary + Drive 2 secondary),
# and installs the nightly backup cron job onto /mnt/data/bulbschat/backups.
# =============================================================================
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
NODE1_DIR="$REPO_DIR/deploy/node1-data"

echo "=== [1/5] Verifying separate physical drives (/var/lib/docker on sdb1 & /srv/data on sdc1 /mnt/data/node1-data.img) ==="
df -h /var/lib/docker /srv/data /mnt/data

echo "=== [2/5] Creating Drive 2 directories under /srv/data/bulbschat and /mnt/data/bulbschat-backups ==="
sudo mkdir -p /srv/data/bulbschat/pg_replica_data \
              /srv/data/bulbschat/wal_archive \
              /srv/data/bulbschat/mongo_replica_data \
              /mnt/data/bulbschat-backups
# PostgreSQL alpine container uid/gid is 70:70; MongoDB is 999:999
sudo chown -R 70:70 /srv/data/bulbschat/pg_replica_data /srv/data/bulbschat/wal_archive
sudo chmod 700 /srv/data/bulbschat/pg_replica_data
sudo chown -R 999:999 /srv/data/bulbschat/mongo_replica_data

if [ ! -f "$NODE1_DIR/.env.node1" ]; then
  echo "ERROR: Create $NODE1_DIR/.env.node1 from .env.node1.example first!"
  exit 1
fi

chmod +x "$NODE1_DIR/init-primary-hba.sh" "$NODE1_DIR/init-replica-node1.sh" "$NODE1_DIR/nightly-backup.sh"

echo "=== [3/5] Starting Dual-Drive PostgreSQL 17 + MongoDB 8 Stack on Node 1 ==="
docker compose --env-file "$NODE1_DIR/.env.node1" -f "$NODE1_DIR/docker-compose.node1.yml" up -d

echo "Waiting for PostgreSQL primary & replica..."
sleep 6
docker exec bulbschat-pg-primary psql -U bulbschat_admin -d bulbschat -c "
  SELECT application_name, client_addr, state, sync_state, replay_lag FROM pg_stat_replication;"

echo "=== [4/5] Initializing MongoDB Replica Set (Drive 1 Primary + Drive 2 Secondary) ==="
docker exec bulbschat-mongo-primary mongosh --quiet --eval '
try {
  rs.status();
  print("MongoDB replica set already initialized.");
} catch (e) {
  rs.initiate({
    _id: "rsBulbs",
    members: [
      { _id: 0, host: "bulbschat-mongo-primary:27017", priority: 2 },
      { _id: 1, host: "bulbschat-mongo-replica:27017", priority: 1 }
    ]
  });
  print("MongoDB replica set rsBulbs initialized.");
}
'

echo "=== [5/5] Installing Nightly Backup Cron Job (02:00 AM -> /mnt/data/bulbschat-backups) ==="
CRON_LINE="0 2 * * * $NODE1_DIR/nightly-backup.sh >> /mnt/data/bulbschat-backups/backup.log 2>&1"
(crontab -l 2>/dev/null | grep -v "nightly-backup.sh" || true; echo "$CRON_LINE") | crontab -

echo "=== Node 1 (192.168.100.100) Data Tier Ready! ==="
echo "  PostgreSQL Primary (Drive 1 /var/lib/docker) : 192.168.100.100:5432"
echo "  PostgreSQL Replica (Drive 2 /srv/data)       : 192.168.100.100:5433"
echo "  MongoDB Primary    (Drive 1 /var/lib/docker) : 192.168.100.100:27017"
echo "  MongoDB Replica    (Drive 2 /srv/data)       : 192.168.100.100:27018"
