#!/usr/bin/env bash
set -euo pipefail

ROOT="/mnt/c/Users/Tech Mehal/Desktop/ADB_project"
cd "$ROOT"

mkdir -p evidence/phase4
sed -i 's/\r$//' cluster/init-replica.sh cluster/init-primary-hba.sh
chmod +x cluster/init-replica.sh cluster/init-primary-hba.sh

COMPOSE="docker compose -f cluster/docker-compose.cluster.yml"

echo "=== [1/7] Starting 3-Site Citus Cluster (3 Primaries + 3 Streaming Replicas) + MongoDB ==="
$COMPOSE down -v >/dev/null 2>&1 || true
$COMPOSE up -d

echo "Waiting for all 6 PostgreSQL/Citus nodes and MongoDB to become ready..."
for node in citus-coord-khi citus-coord-khi-replica citus-worker-lhe citus-worker-lhe-replica citus-worker-isb citus-worker-isb-replica; do
  for i in $(seq 1 60); do
    if docker exec "$node" pg_isready -U bulbschat_admin -d bulbschat >/dev/null 2>&1; then
      echo "  READY: $node"
      break
    fi
    sleep 1
  done
done

for i in $(seq 1 40); do
  if docker exec bulbschat-mongo mongosh --quiet --eval "db.adminCommand('ping').ok" >/dev/null 2>&1; then
    echo "  READY: bulbschat-mongo"
    break
  fi
  sleep 1
done

echo "=== [2/7] Creating Horizontal, Vertical & Derived Fragments Across 3 Sites ==="
docker exec -i citus-coord-khi psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat \
  -f /workspace/sql/01_citus_fragments.sql \
  > evidence/phase4/01_citus_fragments.txt 2>&1

echo "=== [3/7] Measuring Streaming Replication Status & Replication Lag Across All 3 Sites ==="
{
  echo "=== Streaming Replication Status (Primary -> Replica) ==="
  for pair in "citus-coord-khi:citus-coord-khi-replica:Karachi" "citus-worker-lhe:citus-worker-lhe-replica:Lahore" "citus-worker-isb:citus-worker-isb-replica:Islamabad"; do
    IFS=: read -r primary replica site <<< "$pair"
    echo ""
    echo "--- Site: $site ($primary -> $replica) ---"
    docker exec "$primary" psql -U bulbschat_admin -d bulbschat -c "
      SELECT application_name, client_addr, state, sync_state,
             pg_wal_lsn_diff(sent_lsn, replay_lsn) AS replay_lag_bytes,
             write_lag, flush_lag, replay_lag
      FROM pg_stat_replication;"
    docker exec "$replica" psql -U bulbschat_admin -d bulbschat -c "
      SELECT pg_is_in_recovery() AS is_replica,
             pg_last_wal_receive_lsn() AS received_lsn,
             pg_last_wal_replay_lsn() AS replayed_lsn,
             EXTRACT(EPOCH FROM (NOW() - pg_last_xact_replay_timestamp()))::numeric(10,3) AS seconds_since_last_replay;"
  done
} > evidence/phase4/02_replication_lag.txt 2>&1

echo "=== [4/7] Running 3-Site Distributed Join Benchmark (Broadcast vs Co-located vs Repartition) ==="
docker exec -i citus-coord-khi psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat \
  -f /workspace/sql/02_join_strategies.sql \
  > evidence/phase4/03_join_strategies.txt 2>&1

echo "=== [5/7] Running Two-Phase Commit (2PC) Success + Commit-Failure Recovery Demo ==="
{
  echo "========================================================================="
  echo "PART A: SUCCESSFUL TWO-PHASE COMMIT ACROSS LAHORE & ISLAMABAD WORKERS"
  echo "========================================================================="
  for w in citus-worker-lhe citus-worker-isb; do
    docker exec "$w" psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "
      CREATE TABLE IF NOT EXISTS tx_2pc_ledger (
          tx_key TEXT PRIMARY KEY,
          site_name TEXT NOT NULL,
          note TEXT NOT NULL,
          created_at TIMESTAMPTZ DEFAULT NOW()
      );
      DELETE FROM tx_2pc_ledger;"
  done

  echo "--- Phase 1 (PREPARE TRANSACTION) on both sites ---"
  docker exec citus-worker-lhe psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "
    BEGIN;
    INSERT INTO tx_2pc_ledger (tx_key, site_name, note) VALUES ('xfer-001', 'LHE', 'Channel migrated out of Lahore');
    PREPARE TRANSACTION 'bulbs_2pc_ok';"
  docker exec citus-worker-isb psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "
    BEGIN;
    INSERT INTO tx_2pc_ledger (tx_key, site_name, note) VALUES ('xfer-001', 'ISB', 'Channel migrated into Islamabad');
    PREPARE TRANSACTION 'bulbs_2pc_ok';"

  echo "--- Inspecting pg_prepared_xacts before Phase 2 commit ---"
  docker exec citus-worker-lhe psql -U bulbschat_admin -d bulbschat -c "SELECT gid, prepared, owner, database FROM pg_prepared_xacts;"
  docker exec citus-worker-isb psql -U bulbschat_admin -d bulbschat -c "SELECT gid, prepared, owner, database FROM pg_prepared_xacts;"

  echo "--- Phase 2 (COMMIT PREPARED) on both sites ---"
  docker exec citus-worker-lhe psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "COMMIT PREPARED 'bulbs_2pc_ok';"
  docker exec citus-worker-isb psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "COMMIT PREPARED 'bulbs_2pc_ok';"

  echo "--- Verifying committed rows on both sites ---"
  docker exec citus-worker-lhe psql -U bulbschat_admin -d bulbschat -c "SELECT * FROM tx_2pc_ledger;"
  docker exec citus-worker-isb psql -U bulbschat_admin -d bulbschat -c "SELECT * FROM tx_2pc_ledger;"

  echo ""
  echo "========================================================================="
  echo "PART B: 2PC FAILURE DURING COMMIT PHASE (PARTICIPANT CRASH & RECOVERY)"
  echo "========================================================================="
  docker exec citus-worker-lhe psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "
    BEGIN;
    INSERT INTO tx_2pc_ledger (tx_key, site_name, note) VALUES ('xfer-002', 'LHE', '2PC crash test - Lahore prepared');
    PREPARE TRANSACTION 'bulbs_2pc_crash';"
  docker exec citus-worker-isb psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "
    BEGIN;
    INSERT INTO tx_2pc_ledger (tx_key, site_name, note) VALUES ('xfer-002', 'ISB', '2PC crash test - Islamabad prepared');
    PREPARE TRANSACTION 'bulbs_2pc_crash';"

  echo "--- Coordinator commits Lahore, then Islamabad CRASHES (docker restart) before receiving COMMIT PREPARED ---"
  docker exec citus-worker-lhe psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "COMMIT PREPARED 'bulbs_2pc_crash';"
  docker restart citus-worker-isb >/dev/null
  for i in $(seq 1 30); do
    docker exec citus-worker-isb pg_isready -U bulbschat_admin -d bulbschat >/dev/null 2>&1 && break
    sleep 1
  done

  echo "--- After Islamabad restarts, prepared tx 'bulbs_2pc_crash' SURVIVES in WAL (pg_prepared_xacts): ---"
  docker exec citus-worker-isb psql -U bulbschat_admin -d bulbschat -c "SELECT gid, prepared FROM pg_prepared_xacts;"

  echo "--- Recovery Coordinator replays COMMIT PREPARED on Islamabad to restore global atomicity ---"
  docker exec citus-worker-isb psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "COMMIT PREPARED 'bulbs_2pc_crash';"
  docker exec citus-worker-isb psql -U bulbschat_admin -d bulbschat -c "SELECT * FROM tx_2pc_ledger ORDER BY tx_key;"
} > evidence/phase4/04_two_phase_commit.txt 2>&1

echo "=== [6/7] Running Node-Stop, Network-Partition & Replica Failover Promotion Tests ==="
{
  echo "========================================================================="
  echo "TEST 1: NETWORK PARTITION (docker network disconnect citus-worker-isb)"
  echo "========================================================================="
  docker network disconnect bulbschat-cluster-net citus-worker-isb
  echo "Partitioned citus-worker-isb from bulbschat-cluster-net."
  echo "--- Querying distributed table while Islamabad is partitioned (expected error on ISB shards) ---"
  docker exec citus-coord-khi psql -U bulbschat_admin -d bulbschat -c "SELECT region_code, COUNT(*) FROM messages_dist GROUP BY region_code;" || true

  echo "--- Querying local/Lahore data unaffected by partition (single-shard query on KHI/LHE) ---"
  docker exec citus-coord-khi psql -U bulbschat_admin -d bulbschat -c "SELECT COUNT(*) AS reference_channels_available FROM channels_ref;"

  echo "--- Healing network partition (docker network connect) ---"
  docker network connect bulbschat-cluster-net citus-worker-isb
  sleep 2
  docker exec citus-coord-khi psql -U bulbschat_admin -d bulbschat -c "SELECT region_code, COUNT(*) FROM messages_dist GROUP BY region_code ORDER BY region_code;"

  echo ""
  echo "========================================================================="
  echo "TEST 2: NODE STOP (docker stop citus-worker-lhe) & REPLICA PROMOTION FAILOVER"
  echo "========================================================================="
  FAILOVER_START=$(python3 -c 'import time; print(int(time.time()*1000))')
  echo "Stopping Lahore primary (citus-worker-lhe)..."
  docker stop citus-worker-lhe >/dev/null

  echo "--- Confirming citus-worker-lhe-replica is currently in standby recovery mode ---"
  docker exec citus-worker-lhe-replica psql -U bulbschat_admin -d bulbschat -c "SELECT pg_is_in_recovery() AS before_promote_is_recovery;"

  echo "--- Promoting citus-worker-lhe-replica to PRIMARY via pg_promote() ---"
  docker exec citus-worker-lhe-replica psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "SELECT pg_promote(wait => true, wait_seconds => 30);"
  docker exec citus-worker-lhe-replica psql -U bulbschat_admin -d bulbschat -c "SELECT pg_is_in_recovery() AS after_promote_is_recovery;"

  echo "--- Updating Citus coordinator metadata to fail over Lahore worker to promoted replica ---"
  docker exec citus-coord-khi psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "
    SELECT citus_update_node(nodeid, 'citus-worker-lhe-replica', 5432)
    FROM pg_dist_node
    WHERE nodename = 'citus-worker-lhe';"

  FAILOVER_END=$(python3 -c 'import time; print(int(time.time()*1000))')
  echo "Failover completed in $((FAILOVER_END - FAILOVER_START)) ms!"

  echo "--- Verifying distributed reads & writes succeed after failover to promoted replica ---"
  docker exec citus-coord-khi psql -v ON_ERROR_STOP=1 -U bulbschat_admin -d bulbschat -c "
    INSERT INTO messages_dist (region_code, message_id, channel_id, sender_id, content)
    VALUES ('LHE', 999999, 1, 1, 'Post-failover message written to promoted Lahore replica!');
    SELECT region_code, COUNT(*) FROM messages_dist GROUP BY region_code ORDER BY region_code;
    SELECT nodename, isactive FROM pg_dist_node ORDER BY nodeid;"
} > evidence/phase4/05_partition_and_failover.txt 2>&1

echo "=== [7/7] Running MongoDB CRUD, 3 Queries & Embed vs Reference Benchmark ==="
docker exec -i bulbschat-mongo mongosh --quiet /workspace/mongo/01_mongodb_demo.js \
  > evidence/phase4/06_mongodb_demo.txt 2>&1

echo "=== ALL PHASE 4 CLUSTER & NOSQL TESTS COMPLETED! Evidence saved in evidence/phase4/ ==="
ls -lh evidence/phase4/
