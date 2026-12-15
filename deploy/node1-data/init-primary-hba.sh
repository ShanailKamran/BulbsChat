#!/usr/bin/env sh
set -eu
echo "host replication all 0.0.0.0/0 scram-sha-256" >> "$PGDATA/pg_hba.conf"
echo "host all all 192.168.100.0/24 scram-sha-256" >> "$PGDATA/pg_hba.conf"
echo "host all all 172.16.0.0/12 scram-sha-256" >> "$PGDATA/pg_hba.conf"
