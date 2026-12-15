# Part 5 & Part 6 – Distributed Architecture, NoSQL Polyglot Analysis & Cost Estimate

**Project:** BulbsChat  
**Team:** Taha Aleem (`03-134232-103`), Shanail Kamran (`03-134232-079`)  
**Cluster Manifest:** `cluster/docker-compose.cluster.yml` (3 Citus Sites × [Primary + Streaming Replica] + MongoDB 8)  
**Reproducibility:** Run `bash scripts/run-phase4-all.sh` to start the 7-container cluster, build all fragments, and capture all evidence in `evidence/phase4/` in under 10 minutes.

---

## 1. 3-Site Citus Topology & Fragmentation Strategy

BulbsChat distributes data across three regional sites in Pakistan:
- **Karachi (`KHI`)** – `citus-coord-khi` (Coordinator + shard host) + `citus-coord-khi-replica`
- **Lahore (`LHE`)** – `citus-worker-lhe` (Worker 1) + `citus-worker-lhe-replica`
- **Islamabad (`ISB`)** – `citus-worker-isb` (Worker 2) + `citus-worker-isb-replica`

| Fragmentation Type | Table(s) | Strategy & Distribution Key | Correctness (Completeness, Reconstruction, Disjointness) |
|---|---|---|---|
| **Horizontal** | `messages_dist` | Sharded across 3 sites by `region_code` (`KHI`, `LHE`, `ISB`) | Every message belongs to exactly one `region_code` (disjoint); union across shards reconstructs full history (complete). |
| **Vertical** | `users_profile` vs `users_credentials` | `users_profile` replicated as reference table for fast display-name joins; `users_credentials` kept strictly on Coordinator (`KHI`) | Both fragments carry `user_id` PK; `v_users_reconstructed` performs lossless natural join on `user_id`. Sensitive password hashes never leave the coordinator. |
| **Derived** | `read_receipts_dist` | Co-located with `messages_dist` (`colocate_with => 'messages_dist'`) on `region_code` | Every channel's read receipts reside on the exact same shard/node as that channel's messages, enabling zero-shuffle local joins. |

---

## 2. Replication & N / R / W Quorum Analysis

Each regional site maintains **N = 2** copies (1 Primary + 1 Streaming Replica) within the site (or **N = 3** if adding a cross-region DR standby in production).

| Mode | Configuration (`N, R, W`) | Consistency Property (`R + W > N`?) | Latency & Availability Trade-off | BulbsChat Usage |
|---|---|---|---|---|
| **Async Streaming (Default)** | `N = 2, W = 1, R = 1` (primary reads) | Eventual on replica (`R+W = 2 <= 2` if reading replica; strong if reading primary) | Lowest write latency (~1–3 ms); survives replica outage with zero write stall; small RPO window (bytes/ms of WAL lag). | High-volume chat messages & read receipts |
| **Sync Quorum (`synchronous_commit = on`)** | `N = 2, W = 2, R = 1` | **Strong** (`R + W = 3 > 2`) | Zero data loss (RPO = 0) on primary crash, but writes stall if the sole replica goes offline. | Account registration, server ownership transfers |
| **3-Copy Majority Quorum** | `N = 3, W = 2, R = 2` | **Strong** (`R + W = 4 > 3`) | Tolerates 1 node failure without stalling writes or reads; higher WAN RTT across KHI/LHE/ISB. | Production multi-region upgrade path |

*(Live measured streaming replication lag across Karachi, Lahore, and Islamabad is recorded in `evidence/phase4/02_replication_lag.txt` and Section 7 below.)*

---

## 3. Why Relational Is Clearly Better for Unread Counts (Polyglot Justification)

While MongoDB excels at BulbsChat's emoji **reactions** (high-burst embedded arrays) and **rich attachment metadata** (varying EXIF/video/PDF schemas), **PostgreSQL + Citus is decisively superior for Unread Counts**:

1. **Multi-Entity Relational Join & Authorization:** Computing a user's unread counts requires joining `memberships` (which servers they belong to) → `channels` (server channels + DMs) → `read_receipts` (user's watermark `last_read_at`) → `messages` (`created_at > last_read_at AND sender_id <> user_id AND is_deleted = FALSE`).
2. **Co-located Index-Only Scans vs. `$lookup` Scatter-Gather:** In PostgreSQL + Citus, `messages_dist` and `read_receipts_dist` are derived/co-located on `region_code` and served via composite covering B-Tree indexes (`(channel_id, created_at) INCLUDE (sender_id)`). In MongoDB, storing messages and per-user receipts separately forces multi-stage `$lookup` pipelines without native foreign-key guarantees or co-located join plans, while embedding per-user read pointers inside every channel document fails when channels reach 10,000+ members (hitting MongoDB's 16 MB BSON document limit and creating severe write-lock contention).
3. **ACID Trigger & Referential Guarantees:** Soft-deleting a message or revoking a membership immediately and transactionally reflects in `v_user_unread_counts` without stale denormalized counters drifting out of sync.

---

## 4. Comparison of All Five Data Models

| Data Model | Example Engines | Strengths | Weaknesses | Fit for BulbsChat |
|---|---|---|---|---|
| **1. Relational (SQL + Distributed SQL)** | PostgreSQL 17 + Citus, CockroachDB | Strict BCNF integrity, ACID transactions, triggers, FTS, complex joins, mature SQL optimizer | Rigid schema for arbitrary media metadata; horizontal scaling requires careful shard key choice | **Primary Store:** Users, Servers, Channels, Memberships, Messages, ReadReceipts, AuditLog |
| **2. Document (NoSQL)** | MongoDB 8, Couchbase | Flexible nested JSON/BSON schema, fast single-doc reads for embedded reactions & media EXIF, horizontal sharding | Weak multi-collection joins (`$lookup`), 16 MB doc cap, no native FK constraints or row-level audit triggers | **Secondary Polyglot Store:** Emoji reactions & rich attachment metadata |
| **3. Key-Value** | Redis, Valkey, DynamoDB | Sub-millisecond O(1) lookups, native TTL expiration, pub/sub fan-out | No ad-hoc relational queries, joins, or complex range aggregations | **Optional Cache / Backplane:** Presence TTLs, typing indicators, SignalR multi-node backplane |
| **4. Wide-Column (Column-Family)** | Apache Cassandra, ScyllaDB | Massive linear write throughput for append-only `(channel_id, bucket)` chat logs, tunable consistency | No joins, no ACID transactions across partitions, poor ad-hoc search/unread aggregations | Rejected for BulbsChat scale (overkill ops complexity; cannot easily satisfy Assignment relational & ACID requirements) |
| **5. Graph** | Neo4j, Amazon Neptune | Fast multi-hop traversal (friend-of-friend recommendations, social influence graphs) | Poor fit for high-volume chronological time-series message logs and tabular aggregations | Not needed (BulbsChat hierarchy `Server -> Channel -> Message` is shallow, 2 hops max) |

---

## 5. Peak-Load Cost Estimate (Monthly USD Comparison)

**Peak Load Assumption (3x Assignment Burst):**  
- ~1,350 write TPS / ~2,500 read QPS during peak bursts  
- ~50 GB active relational + index + WAL storage (with 30-day backups) + ~10 GB MongoDB + ~100 GB attachment/media storage  
- 1 TB/month egress across desktop & mobile clients

| Deployment Option | Sizing / Configuration | Monthly Compute & DB | Storage & Backups | Network / Egress | **Est. Monthly Total (USD)** | Trade-off Summary |
|---|---|---:|---:|---:|---:|---|
| **1. On-Prem Debian Server (BulbsChat Current)** | Existing dedicated Debian server (8 vCPU, 16–32 GB RAM, NVMe) + Caddy + Docker + GitHub self-hosted runner | \$0 (amortized hardware ~\$25/mo + ~\$15 power/ISP) | \$0 (local NVMe + optional \$5 Backblaze B2 offsite backup) | \$0 (ISP flat rate) | **~\$45 / mo** *(incremental cash cost: ~\$5–15/mo)* | Lowest cost by 5x–15x; full control over Citus/PostgreSQL internals; single-host hardware/power SPOF. |
| **2. Cloud VMs (Self-Managed on Hetzner / DigitalOcean / AWS EC2)** | 3× 4 vCPU / 8 GB RAM VMs (KHI/regional Citus + app) + 1× 2 vCPU / 4 GB MongoDB | \$140 | \$25 (NVMe + snapshots) | \$15 | **~\$180 / mo** | Great price/performance, multi-VM fault isolation, still requires manual patching, failover & WAL backup scripts. |
| **3. Managed DBaaS (AWS RDS Postgres / Azure Cosmos DB for PostgreSQL + MongoDB Atlas)** | Managed Citus/Postgres primary + read replica (`db.m6i.xlarge` equiv.) + Atlas M10 + App VM | \$520 | \$65 | \$90 | **~\$675 / mo** | Automated backups, PITR, managed failover & patching; 15x cost of on-prem Debian; high cloud egress fees. |
| **4. Managed Distributed SQL (CockroachDB Cloud / Google Cloud Spanner)** | Multi-region 3-node serverless/dedicated cluster (3× 4 vCPU) + App tier | \$950 | \$110 | \$120 | **~\$1,180 / mo** | Zero-RPO multi-region Raft survivability & automatic rebalancing; highest cost and cross-region write latency overhead. |

**Recommendation:** For a student/startup team on a strict budget, **On-Prem Debian** (Phase 5) achieves full functionality at ~\$5–\$45/mo, with a clean Docker Compose migration path to **Self-Managed Cloud VMs (~\$180/mo)** when 99.9% uptime SLA is required.

---

## 6. Live Measured Cluster & NoSQL Results (From `evidence/phase4/`)

### 6.1 Streaming Replication Lag Across All 3 Sites (`02_replication_lag.txt`)
| Site | Primary → Replica | State | `replay_lag_bytes` | `write_lag` | `flush_lag` | `replay_lag` |
|---|---|---|---:|---:|---:|---:|
| Karachi (`KHI`) | `citus-coord-khi` → `citus-coord-khi-replica` | `streaming` (`async`) | 4,992 B | `0.48 ms` | `1.17 ms` | `1.58 ms` |
| Lahore (`LHE`) | `citus-worker-lhe` → `citus-worker-lhe-replica` | `streaming` (`async`) | 0 B | `0.19 ms` | `1.28 ms` | `1.59 ms` |
| Islamabad (`ISB`) | `citus-worker-isb` → `citus-worker-isb-replica` | `streaming` (`async`) | 0 B | `0.28 ms` | `1.42 ms` | `2.48 ms` |

### 6.2 3-Site Distributed Join Strategy Comparison (`03_join_strategies.txt`)
| Join Strategy | Tables Joined | Citus Tasks / Shuffle | Measured Execution Time | Relative Speed |
|---|---|---|---:|---:|
| **Co-located Join** | `messages_dist` ⋈ `read_receipts_dist` (`region_code`) | 6 local tasks, **0 network shuffle** | **`15.687 ms`** | **1.0× (Fastest)** |
| **Broadcast Join** | `messages_dist` ⋈ `channels_ref` (reference table) | 6 tasks, 478 B returned | **`47.681 ms`** | 3.0× slower |
| **Repartition Join** | `messages_dist` (`region_code`) ⋈ `user_activity_dist` (`user_id`) | 12 MapMergeJob shuffle tasks | **`417.122 ms`** | **26.6× slower** |

### 6.3 Two-Phase Commit, Network Partition & Replica Promotion Failover (`04_two_phase_commit.txt`, `05_partition_and_failover.txt`)
- **2PC Normal & Crash Recovery:** `PREPARE TRANSACTION 'bulbs_2pc_crash'` survived a forced `docker restart citus-worker-isb` in WAL (`pg_prepared_xacts`) and completed atomically via `COMMIT PREPARED`.
- **Network Partition:** `docker network disconnect bulbschat-cluster-net citus-worker-isb` isolated Islamabad shards while local reference reads remained available; reconnecting restored full 60,000-row visibility (`KHI: 20,000`, `LHE: 20,000`, `ISB: 20,000`).
- **Node Stop & Replica Promotion Failover:** Stopped `citus-worker-lhe`, promoted `citus-worker-lhe-replica` via `pg_promote()` (`pg_is_in_recovery`: `t` → `f`), updated coordinator metadata (`citus_update_node`), and committed a live post-failover write (`LHE` count `20,000` → `20,001`) in **`1,478 ms` (1.48 s)**.

### 6.4 MongoDB Embed vs. Reference Benchmark (`06_mongodb_demo.txt`)
- Dataset: **10,000 reactions** across **200 messages** + **500 semi-structured attachment metadata** docs (images with EXIF, videos with codec/resolution/duration, PDFs with page counts).
- **50-Message Chat Page Read:** Embedded `message_reactions` = **`7 ms`** vs. Referenced `reaction_events` aggregation = **`11 ms`** (**1.57× faster** with zero `$group` pipeline overhead).
