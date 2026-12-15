# Part 3 & Part 4 – Query Optimization, Indexing, Transactions & Recovery

**Project:** BulbsChat  
**Team:** Taha Aleem (`03-134232-103`), Shanail Kamran (`03-134232-079`)  
**Evidence Folder:** `evidence/phase3/`  
**Dataset Seed (Group Number):** `79` — **631,205 total rows** (`180,000` messages, `180,000` read receipts, `150,000` memberships, `60,000` attachments, `50,000` audit_log, `10,005` users, `1,000` channels, `200` servers), **Zipf top 1% channels = 45.99%** (`82,773 / 180,000` messages), **dirty traffic = 6.59%** (`6,371` late/out-of-order + `5,500` duplicate retries rejected).

---

## 1. Before vs. After Tuning Summary (5 Query Classes)

All plans were captured live with `EXPLAIN (ANALYZE, BUFFERS)` in `evidence/phase3/02_queries_before_after.txt`.

| Query | Class | Baseline Time (Buffers) | Optimizations Applied (2+ per Query, Incl. Non-Index) | Tuned Time (Buffers) | Speedup |
|---|---|---:|---|---:|---:|
| **Q1** | Multi-table Join (`messages ⋈ users ⋈ channels`) | `2.850 ms` (3,252 bufs) | 1. Partial composite index `(sender_id, client_sent_at DESC)`<br/>2. **Query Rewrite** (CTE Top-50 pushdown before joining `users` & `channels`) | **`1.460 ms`** (399 bufs) | **2.0×** (88% less I/O) |
| **Q2** | 30-Day Server Daily Aggregation | `73.710 ms` (11,364 bufs + 2.9 MB disk sort) | 1. **Materialized View** (`mv_server_channel_daily_stats`)<br/>2. Composite index `(msg_day DESC, total_messages DESC)` | **`1.606 ms`** (720 bufs) | **45.9×** |
| **Q3** | Correlated Subquery (User Unread Counts) | `169.311 ms` (106,005 bufs + 4,146 written) | 1. **Query Rewrite** (correlated SubPlan → CTE + `LEFT JOIN`)<br/>2. Covering indexes `idx_p3_messages_channel_created_inc` & `idx_p3_read_receipts_user_ch` | **`130.066 ms`** (0 written) | **1.3×** (zero disk writes) |
| **Q4** | Top-10 Hot Channels + Attachment Bytes | `279.004 ms` (12.8 MB external disk merge sort) | 1. **Materialized View** with pre-aggregated attachment sums<br/>2. HashAggregate + Top-N heapsort over 23k summary rows | **`11.988 ms`** (384 bufs) | **23.3×** |
| **Q5** | 7-Day Time-Range Regional Aggregation | `42.430 ms` (9,024 bufs, Parallel Seq Scan) | 1. **Declarative Range Partitioning** (`messages_partitioned` by `client_sent_at`)<br/>2. Local partial index `(client_sent_at, region_code)` + Partition Pruning (`Subplans Removed: 2`) | **`17.214 ms`** (722 bufs) | **2.5×** (92% less I/O) |

---

## 2. Optimizer Deep-Dive for 2 Queries (Relational Algebra, Heuristics, Cost & Statistics)

### 2.1 Query Q2 – 30-Day Daily Message Volume per Server

**Naive Relational Algebra Tree (Before Heuristic & Materialized Rewrite):**
```text
τ_{msg_day DESC, total_messages DESC} (LIMIT 25)
  └── γ_{s.name, date_trunc('day', m.client_sent_at); COUNT(m.id), COUNT(DISTINCT m.sender_id)}
        └── σ_{m.is_deleted = FALSE ∧ m.client_sent_at >= NOW() - 30d}
              └── (messages m ⋈_{m.channel_id = c.id} channels c) ⋈_{c.server_id = s.id} servers s
```

- **Heuristic Optimization Applied:**
  1. **Selection Pushdown ($\sigma$ below $\bowtie$):** PostgreSQL pushes `NOT is_deleted AND client_sent_at >= NOW() - 30d` directly onto the leaf scan of `messages`, discarding 60,126 older rows before joining `channels` and `servers`.
  2. **Projection Pushdown ($\pi$):** Only `(id, channel_id, sender_id, client_sent_at)` are carried up from `messages`, avoiding wide `content` / `search_vector` payloads in the sort buffer.
  3. **Non-Index Pre-Aggregation (Materialized View):** Replacing the 3-way join + external disk sort (`2,936 kB` temp spill) with `mv_server_channel_daily_stats` collapses 180,000 rows into 23,394 daily channel buckets.
- **Cost-Based Choice:** Before tuning, the planner estimated 120,158 surviving rows (~67% selectivity over a 45-day table), so it rejected an index scan on `messages` and chose a **Parallel Seq Scan (2 workers)** + **Memoize + Nested Loop** on small dimension tables (`channels`, `servers`). After creating the materialized view and index `idx_mv_stats_day_msgs`, estimated cost dropped from `45,087.83` to `149.55` (`45.9×` faster).

### 2.2 Query Q5 – 7-Day Time-Range Scan & Stale vs. Updated Statistics

**Relational Algebra Tree (After Partition Pruning):**
```text
γ_{region_code; COUNT(*), MIN(client_sent_at), MAX(client_sent_at)}
  └── ⋃ (Partition Pruning eliminates messages_part_older & messages_part_30_14)
        ├── σ_{14d <= client_sent_at < 7d ∧ NOT is_deleted} (messages_part_14_7)
        └── σ_{14d <= client_sent_at < 7d ∧ NOT is_deleted} (messages_part_recent)
```

- **Cost-Based Choice:** On the unpartitioned 180k-row heap, scanning 15.5% of the table (`27,963` rows) had lower total cost via Parallel Seq Scan (`12,016.74`) than random heap fetches across 9,024 pages. On `messages_partitioned`, PostgreSQL statically/dynamically pruned 2 of 4 partitions (`Subplans Removed: 2`), cutting shared buffers from `9,024` to `722` (`92%` reduction) and choosing a Seq Scan on `messages_part_14_7` (dense match) paired with a **Bitmap Index Scan** on `messages_part_recent` (sparse boundary overlap).
- **Stale vs. Updated Statistics (`ANALYZE`):** In Section A of `02_queries_before_after.txt`, resetting stats (`pg_stat_reset_single_table_counters`) vs running `ANALYZE` refined planner row estimates (`4,151` → `4,247` rows/worker vs actual `3,346`) and updated `pg_stats` histograms/MCVs on `region_code` and `client_sent_at`, improving execution from `28.428 ms` to `23.470 ms`.

---

## 3. Indexing Internals: B-Tree vs. Hash, `pageinspect` & Rejected Index

From `evidence/phase3/03_indexing_pageinspect.txt`:

| Index Name | Type | Access Pattern | Size | Tree Height (`bt_metap`) | Leaf `live_items` / `avg_item_size` (`bt_page_stats`) | Equality Lookup |
|---|---|---|---:|---:|---:|---:|
| `idx_messages_channel_timeline` | B-Tree (partial) | Channel history range + sort | 14 MB | **3** | 82 items / 47 B | — |
| `idx_p3_messages_sender_sent` | B-Tree (partial) | User timeline join | 7,232 kB | **3** | — | — |
| `idx_p3_btree_client_msg_id` | B-Tree | Exact UUID idempotency + sort | 5,568 kB | **3** | 262 items / 24 B | `0.085 ms` |
| `idx_p3_hash_client_msg_id` | **Hash** | Equality-only UUID lookup | 5,136 kB | N/A (buckets) | N/A | **`0.040 ms`** |

- **B-Tree vs. Hash Takeaway:** Hash is ~8% smaller and faster for pure `=` lookups (`0.040 ms` vs `0.085 ms`), but cannot support range predicates (`<`, `BETWEEN`), `ORDER BY`, or multi-column `UNIQUE` constraints. B-Tree stays mandatory for `(channel_id, client_sent_at DESC)` and idempotency uniqueness.
- **Rejected Index (`idx_p3_rejected_wide_messages` on `(region_code, is_deleted, lower(left(content, 120)), created_at DESC, sender_id)`):**
  - Consumed **27 MB** (nearly 2× larger than the main timeline index), took **914.15 ms** to build, and increased 5,000-row insert batch latency from **`1,026.28 ms` → `1,049.00 ms`** (plus significant WAL bloat). Dropped after measurement.

---

## 4. Transactions: Schedules, Precedence Graphs, Isolation Matrix & Deadlock

### 4.1 Four Transactions (`T1`–`T4`) & Conflict Serializability

Consider four BulbsChat transactions operating on shared items $C$ (channel metadata/unread counter), $M$ (messages table), and $R$ (read receipts):
- **$T_1$ (Send Message):** $R(C), W(M), W(C)$
- **$T_2$ (Mark Read):** $R(M), W(R), W(C)$
- **$T_3$ (Unread Dashboard):** $R(C), R(R)$
- **$T_4$ (Edit Message):** $R(M), W(M)$

**Schedule $S_1$ (Conflict-Serializable — Equivalent to $T_1 \to T_4 \to T_2 \to T_3$):**
$$R_1(C), W_1(M), W_1(C), R_4(M), W_4(M), R_2(M), W_2(R), W_2(C), R_3(C), R_3(R)$$
Precedence graph is **acyclic** ($T_1 \to T_4 \to T_2 \to T_3$ and $T_1 \to T_2 \to T_3$).

```mermaid
flowchart LR
    T1["T1 (Send Message)"] --> T4["T4 (Edit Message)"]
    T4 --> T2["T2 (Mark Read)"]
    T1 --> T2
    T2 --> T3["T3 (Unread Dashboard)"]
```

**Schedule $S_2$ (Non-Serializable — Cycle $T_1 \leftrightarrow T_2$):**
$$R_1(C), W_1(M), R_2(M), W_2(R), W_2(C), W_1(C), R_3(C), R_3(R)$$
Conflicts: $W_1(M) \to R_2(M)$ gives edge $T_1 \to T_2$, while $W_2(C) \to W_1(C)$ (and $R_1(C) \to W_2(C)$) creates a cycle $T_1 \to T_2 \to T_1$ (Lost Update on $C$!).

```mermaid
flowchart LR
    T1["T1 (Send Message)"] -->|"W1(M) -> R2(M)"| T2["T2 (Mark Read)"]
    T2 -->|"W2(C) -> W1(C)"| T1
    T2 -->|"W2(R) -> R3(R)"| T3["T3 (Unread Dashboard)"]
```

### 4.2 Observed Isolation Anomaly Matrix (Live PostgreSQL 17 – `evidence/phase3/05_isolation_and_deadlock.txt`)

| Isolation Level | Dirty Read | Non-Repeatable Read | Phantom Read | Lost Update |
|---|---|---|---|---|
| `READ UNCOMMITTED` | **Prevented** (PG MVCC maps to RC; saw `10`, not `999`) | Possible | Possible | Possible |
| `READ COMMITTED` *(PG Default)* | Prevented | **Observed** (`10` → `25`) | **Observed** (`2` → `3`) | Possible |
| `REPEATABLE READ` | Prevented | **Prevented** (`25` → `25`) | **Prevented** (PG snapshot isolation) | **Prevented** (`ERROR: could not serialize access`, `40001`) |
| `SERIALIZABLE` | Prevented | Prevented | **Prevented** (`3` → `3`) | Prevented (SSI `40001`) |

### 4.3 Real Deadlock & Wait-For Graph (Live Capture)

From `evidence/phase3/05_isolation_and_deadlock.txt`:
- Session A (PID 186, Tx 970) updated `p3_iso_channels.id = 1`, then requested lock on `id = 2`.
- Session B (PID 185, Tx 971) updated `p3_iso_channels.id = 2`, then requested lock on `id = 1`.
- PostgreSQL's deadlock detector aborted Session B (`SQLSTATE 40P01: deadlock detected`) and let Session A commit.

```mermaid
flowchart LR
    P186["Session A (PID 186, Tx 970)<br/>Holds row id=1"] -->|"Waits for ShareLock on Tx 971 (row id=2)"| P185["Session B (PID 185, Tx 971)<br/>Holds row id=2"]
    P185 -->|"Waits for ShareLock on Tx 970 (row id=1)"| P186
```

---

## 5. Recovery Log Exercise (6 Transactions, Checkpoint, Crash, Redo & Undo Sets)

Consider the following Write-Ahead Log (WAL) recorded before an unexpected power failure (crash at LSN 18):

| LSN | Record | Details | Status at Crash |
|---:|---|---|---|
| 1 | `<START T1>` | User registration | Committed before checkpoint |
| 2 | `<T1, users.u1, old=NULL, new=active>` | | |
| 3 | `<COMMIT T1>` | | **Committed (pre-ckpt)** |
| 4 | `<START T2>` | Create server | Committed after checkpoint |
| 5 | `<T2, servers.s1, old=NULL, new='KHI'>` | | |
| 6 | `<START T3>` | Send message batch | Active across crash |
| 7 | `<T3, messages.m1, old=NULL, new='Hi'>` | | |
| 8 | **`<BEGIN CHECKPOINT {T2, T3}>`** | Active transactions at checkpoint | |
| 9 | **`<END CHECKPOINT>`** | Dirty pages flushed through LSN 8 | |
| 10 | `<START T4>` | Edit message | Committed after checkpoint |
| 11 | `<T4, messages.m0, old='v1', new='v2'>` | | |
| 12 | `<COMMIT T2>` | | **Committed (post-ckpt)** |
| 13 | `<START T5>` | Mark read receipt | Aborted/uncommitted at crash |
| 14 | `<T5, read_receipts.r1, old=10, new=15>` | | |
| 15 | `<COMMIT T4>` | | **Committed (post-ckpt)** |
| 16 | `<START T6>` | Delete channel | Uncommitted at crash |
| 17 | `<T6, channels.c9, old='open', new='del'>` | | |
| 18 | **💥 SYSTEM CRASH** | Power lost before `T3, T5, T6` commit | |

### ARIES / WAL Recovery Sets
1. **Analysis Phase (Scan forward from `<BEGIN CHECKPOINT {T2, T3}>`):**
   - `T1`: Committed before checkpoint (already flushed to disk; **no action needed**).
   - **REDO Set (Committed after checkpoint):** `{T2, T4}` → Replay forward: `LSN 5 (servers.s1='KHI')`, `LSN 11 (messages.m0='v2')`.
   - **UNDO Set (Active / uncommitted at crash):** `{T3, T5, T6}` → Roll back in reverse LSN order writing CLR records:
     1. `LSN 17`: restore `channels.c9 = 'open'` (`T6`)
     2. `LSN 14`: restore `read_receipts.r1 = 10` (`T5`)
     3. `LSN 7`: delete/restore `messages.m1 = NULL` (`T3`)

---

## 6. Real `pg_basebackup` & Restore RPO / RTO Verification

*(Full timed output captured in `evidence/phase3/06_backup_restore.txt`.)*
- **Targets:** `RPO <= 60 seconds` (with continuous WAL streaming/archiving), `RTO <= 120 seconds`.
- **Procedure:** Full compressed tar basebackup with streaming WAL (`pg_basebackup -Ft -z -X stream --checkpoint=fast`), restored into a fresh PostgreSQL 17 container and verified for exact row-count parity across all 8 tables (`641,205` rows total including Phase 3 audit entries).
- **Measured Results:**
  - **Backup Duration:** `9,000 ms` (`9.0 s`), compressed archive size `51.5 MB` (364 MB raw cluster)
  - **Measured RTO (Extract + Start + `pg_isready`):** **`4,751 ms` (`4.75 s`)** vs. target `<= 120 s` → **PASS**
  - **Measured RPO:** **0 rows lost** (`users=10005, servers=200, channels=1000, memberships=150000, messages=180000, read_receipts=180000, attachments=60000, audit_log=60000` before and after restore) → **PASS**
