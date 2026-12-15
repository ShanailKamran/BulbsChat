#!/usr/bin/env bash
set -euo pipefail

PRIMARY_HOST="${PRIMARY_HOST:?PRIMARY_HOST is required}"
PGDATA="${PGDATA:-/var/lib/postgresql/data}"
PGUSER="${POSTGRES_USER:-bulbschat_admin}"
export PGPASSWORD="${POSTGRES_PASSWORD:-bulbschat_cluster_pass}"

if [ ! -s "$PGDATA/PG_VERSION" ]; then
  echo "[Replica] Waiting for primary $PRIMARY_HOST:5432..."
  until pg_isready -h "$PRIMARY_HOST" -p 5432 -U "$PGUSER" >/dev/null 2>&1; do
    sleep 1
  done

  echo "[Replica] Taking base backup from $PRIMARY_HOST..."
  rm -rf "${PGDATA:?}"/*
  pg_basebackup -h "$PRIMARY_HOST" -p 5432 -U "$PGUSER" -D "$PGDATA" -Fp -Xs -P -R
  chown -R postgres:postgres "$PGDATA"
  chmod 700 "$PGDATA"
  echo "[Replica] Base backup complete. Starting hot standby..."
fi

exec docker-entrypoint.sh postgres \
  -c shared_preload_libraries=citus \
  -c hot_standby=on \
  -c wal_level=replica \
  -c max_wal_senders=10 \
  -c max_replication_slots=10 \
  -c max_prepared_transactions=64
