# Cluster Configurations (Phase 4 – 3-Site Citus + Replicas + MongoDB)

## Topology (7 Containers, One Command)
- **Karachi (`KHI`)**: `citus-coord-khi` (Coordinator Primary, `:5540`) + `citus-coord-khi-replica` (Streaming Replica, `:5541`)
- **Lahore (`LHE`)**: `citus-worker-lhe` (Worker 1 Primary, `:5542`) + `citus-worker-lhe-replica` (Streaming Replica, `:5543`)
- **Islamabad (`ISB`)**: `citus-worker-isb` (Worker 2 Primary, `:5544`) + `citus-worker-isb-replica` (Streaming Replica, `:5545`)
- **MongoDB 8**: `bulbschat-mongo` (`:27017`) for emoji reactions and semi-structured attachment metadata

## Start Cluster with One Command
```bash
docker compose -f cluster/docker-compose.cluster.yml up -d
```

## Reproduce All Phase 4 Distributed, Failover & NoSQL Results (< 10 Minutes)
```bash
bash scripts/run-phase4-all.sh
```
Raw evidence files are saved automatically in `evidence/phase4/`:
- `01_citus_fragments.txt` — Horizontal (`messages_dist`), Vertical (`users_profile` vs `users_credentials`), and Derived (`read_receipts_dist`) fragments + shard distribution across all 3 sites
- `02_replication_lag.txt` — Live `pg_stat_replication` and replica LSN replay lag across Karachi, Lahore & Islamabad
- `03_join_strategies.txt` — 3-site Broadcast vs. Co-located vs. Repartition join `EXPLAIN (ANALYZE, BUFFERS)` timings
- `04_two_phase_commit.txt` — 2PC success + participant crash during commit & WAL recovery (`pg_prepared_xacts`)
- `05_partition_and_failover.txt` — Network partition (`docker network disconnect`), node stop (`docker stop`), and live replica promotion failover (`pg_promote()`)
- `06_mongodb_demo.txt` — MongoDB CRUD, 3 queries, and Embed vs. Reference benchmark
