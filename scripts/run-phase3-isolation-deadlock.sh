#!/usr/bin/env bash
set -euo pipefail

CONTAINER="${POSTGRES_CONTAINER:-bulbschat-postgres}"
DB_USER="${POSTGRES_USER:-bulbschat_admin}"
DB_NAME="${POSTGRES_DB:-bulbschat}"

psql_exec() {
  docker exec -i "$CONTAINER" psql -v ON_ERROR_STOP=1 -U "$DB_USER" -d "$DB_NAME" -c "$1"
}

echo "========================================================================="
echo "BulbsChat – Phase 3: Isolation Levels & Real Deadlock Live Demonstration"
echo "========================================================================="

# Setup clean scratch table for deterministic concurrent isolation & deadlock experiments
psql_exec "
DROP TABLE IF EXISTS p3_iso_channels;
CREATE TABLE p3_iso_channels (
    id INT PRIMARY KEY,
    name TEXT NOT NULL,
    unread_counter INT NOT NULL
);
INSERT INTO p3_iso_channels VALUES (1, 'hot-general', 10), (2, 'hot-announcements', 20);
"

echo ""
echo "--- 1. DIRTY READ TEST (READ UNCOMMITTED in PostgreSQL MVCC) ---"
docker exec -i "$CONTAINER" psql -U "$DB_USER" -d "$DB_NAME" <<'SQL' >/tmp/iso_dirty_a.log 2>&1 &
BEGIN;
UPDATE p3_iso_channels SET unread_counter = 999 WHERE id = 1;
SELECT pg_sleep(1.5);
ROLLBACK;
SQL
PID_A=$!
sleep 0.4
echo "Session B reading under READ UNCOMMITTED while Session A holds uncommitted 999:"
psql_exec "BEGIN TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SELECT id, unread_counter AS observed_in_read_uncommitted FROM p3_iso_channels WHERE id = 1; COMMIT;"
wait $PID_A
echo "Result: PostgreSQL MVCC returns 10 (no dirty read possible; READ UNCOMMITTED behaves as READ COMMITTED)."

echo ""
echo "--- 2. NON-REPEATABLE READ (READ COMMITTED vs REPEATABLE READ) ---"
docker exec -i "$CONTAINER" psql -U "$DB_USER" -d "$DB_NAME" <<'SQL' >/tmp/iso_nrr_rc.log 2>&1 &
BEGIN TRANSACTION ISOLATION LEVEL READ COMMITTED;
SELECT 'RC_Read_1' AS step, unread_counter FROM p3_iso_channels WHERE id = 1;
SELECT pg_sleep(1.5);
SELECT 'RC_Read_2' AS step, unread_counter FROM p3_iso_channels WHERE id = 1;
COMMIT;
SQL
PID_RC=$!
sleep 0.5
psql_exec "UPDATE p3_iso_channels SET unread_counter = 25 WHERE id = 1;" >/dev/null
wait $PID_RC
cat /tmp/iso_nrr_rc.log

echo "Now repeating under REPEATABLE READ (snapshot prevents anomaly):"
docker exec -i "$CONTAINER" psql -U "$DB_USER" -d "$DB_NAME" <<'SQL' >/tmp/iso_nrr_rr.log 2>&1 &
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ;
SELECT 'RR_Read_1' AS step, unread_counter FROM p3_iso_channels WHERE id = 1;
SELECT pg_sleep(1.5);
SELECT 'RR_Read_2' AS step, unread_counter FROM p3_iso_channels WHERE id = 1;
COMMIT;
SQL
PID_RR=$!
sleep 0.5
psql_exec "UPDATE p3_iso_channels SET unread_counter = 40 WHERE id = 1;" >/dev/null
wait $PID_RR
cat /tmp/iso_nrr_rr.log

echo ""
echo "--- 3. PHANTOM READ (READ COMMITTED vs REPEATABLE READ / SERIALIZABLE) ---"
docker exec -i "$CONTAINER" psql -U "$DB_USER" -d "$DB_NAME" <<'SQL' >/tmp/iso_ph_rc.log 2>&1 &
BEGIN TRANSACTION ISOLATION LEVEL READ COMMITTED;
SELECT 'RC_Count_1' AS step, COUNT(*) FROM p3_iso_channels WHERE unread_counter >= 15;
SELECT pg_sleep(1.5);
SELECT 'RC_Count_2' AS step, COUNT(*) FROM p3_iso_channels WHERE unread_counter >= 15;
COMMIT;
SQL
PID_PH1=$!
sleep 0.5
psql_exec "INSERT INTO p3_iso_channels VALUES (3, 'phantom-channel', 50);" >/dev/null
wait $PID_PH1
cat /tmp/iso_ph_rc.log

echo "Now repeating under SERIALIZABLE (snapshot prevents phantom):"
docker exec -i "$CONTAINER" psql -U "$DB_USER" -d "$DB_NAME" <<'SQL' >/tmp/iso_ph_ser.log 2>&1 &
BEGIN TRANSACTION ISOLATION LEVEL SERIALIZABLE;
SELECT 'SER_Count_1' AS step, COUNT(*) FROM p3_iso_channels WHERE unread_counter >= 15;
SELECT pg_sleep(1.5);
SELECT 'SER_Count_2' AS step, COUNT(*) FROM p3_iso_channels WHERE unread_counter >= 15;
COMMIT;
SQL
PID_PH2=$!
sleep 0.5
psql_exec "INSERT INTO p3_iso_channels VALUES (4, 'phantom-channel-2', 60);" >/dev/null
wait $PID_PH2
cat /tmp/iso_ph_ser.log

echo ""
echo "--- 4. LOST UPDATE (READ COMMITTED allows overwrite vs REPEATABLE READ aborts with 40001) ---"
psql_exec "UPDATE p3_iso_channels SET unread_counter = 100 WHERE id = 1;" >/dev/null
docker exec -i "$CONTAINER" psql -U "$DB_USER" -d "$DB_NAME" <<'SQL' >/tmp/iso_lu_a.log 2>&1 &
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ;
SELECT unread_counter FROM p3_iso_channels WHERE id = 1;
SELECT pg_sleep(1.2);
UPDATE p3_iso_channels SET unread_counter = 110 WHERE id = 1;
COMMIT;
SQL
PID_LUA=$!
sleep 0.4
psql_exec "BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ; UPDATE p3_iso_channels SET unread_counter = 105 WHERE id = 1; COMMIT;" >/dev/null
wait $PID_LUA || true
echo "Session A output under REPEATABLE READ (expected serialization failure 40001):"
cat /tmp/iso_lu_a.log

echo ""
echo "--- 5. REAL DEADLOCK DEMO (2 Concurrent Sessions -> PostgreSQL SQLSTATE 40P01) ---"
docker exec -i "$CONTAINER" psql -U "$DB_USER" -d "$DB_NAME" <<'SQL' >/tmp/deadlock_a.log 2>&1 &
BEGIN;
UPDATE p3_iso_channels SET unread_counter = unread_counter + 1 WHERE id = 1;
SELECT pg_sleep(1.0);
UPDATE p3_iso_channels SET unread_counter = unread_counter + 1 WHERE id = 2;
COMMIT;
SQL
PID_DA=$!

docker exec -i "$CONTAINER" psql -U "$DB_USER" -d "$DB_NAME" <<'SQL' >/tmp/deadlock_b.log 2>&1 &
BEGIN;
UPDATE p3_iso_channels SET unread_counter = unread_counter + 1 WHERE id = 2;
SELECT pg_sleep(1.0);
UPDATE p3_iso_channels SET unread_counter = unread_counter + 1 WHERE id = 1;
COMMIT;
SQL
PID_DB=$!

wait $PID_DA || true
wait $PID_DB || true

echo "Session A log:"
cat /tmp/deadlock_a.log
echo "Session B log:"
cat /tmp/deadlock_b.log

# Cleanup scratch table
psql_exec "DROP TABLE IF EXISTS p3_iso_channels;" >/dev/null
echo "=== Isolation & Deadlock Live Demo Complete ==="
