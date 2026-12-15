#!/usr/bin/env sh
set -eu

PRIMARY_HOST="${PRIMARY_HOST:-bulbschat-pg-primary}"
PGDATA="${PGDATA:-/var/lib/postgresql/data}"
PGUSER="${POSTGRES_USER:-bulbschat_admin}"
export PGPASSWORD="${POSTGRES_PASSWORD:?POSTGRES_PASSWORD required}"

if [ ! -s "$PGDATA/PG_VERSION" ]; then
  echo "[Node1-Replica] Waiting for primary $PRIMARY_HOST:5432..."
  until pg_isready -h "$PRIMARY_HOST" -p 5432 -U "$PGUSER" >/dev/null 2>&1; do
    sleep 1
  done

  echo "[Node1-Replica] Running pg_basebackup onto /mnt/data drive..."
  rm -rf "${PGDATA:?}"/*
  pg_basebackup -h "$PRIMARY_HOST" -p 5432 -U "$PGUSER" -D "$PGDATA" -Fp -Xs -P -R
  chown -R postgres:postgres "$PGDATA"
  chmod 700 "$PGDATA"
  echo "[Node1-Replica] Streaming replica initialized on /mnt/data."
fi

exec docker-entrypoint.sh postgres -c hot_standby=on
