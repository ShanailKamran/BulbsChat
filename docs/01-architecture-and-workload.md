# Part 1 – Architecture, Workload Analysis & Database Selection

**Project:** BulbsChat  
**Team:** Taha Aleem (`03-134232-103`), Shanail Kamran (`03-134232-079`)  
**Part 1 Lead:** Shanail Kamran (`03-134232-079`)  
**Target Scale (Assignment Baseline):** 150,000+ messages, 600,000+ total relational rows across 3 regional sites (`KHI` Karachi, `LHE` Lahore, `ISB` Islamabad), with Zipf traffic skew (top 1% of channels generating ≈40% of messages) and 5%+ duplicate/out-of-order client retries.

---

## 1. Workload Characterization Table (10 Operations)

| # | Operation | Type | Expected Mix / Peak QPS | p95 Latency Target | Consistency Requirement | Access Pattern & Hot Keys |
|---|---|---|---|---|---|---|
| W1 | **Send channel / DM message** (with idempotency key `client_message_id`) | Write | 32% / 450 TPS (3x burst: 1,350 TPS) | < 40 ms | Strong (single-channel monotonic order + deduplication) | Point insert into `messages`, FK membership check, update `channels.last_message_at`; heavy Zipf hotspot on top 1% channels |
| W2 | **Fetch recent channel history (keyset paging)** | Read | 28% / 600 QPS | < 25 ms | Read-your-own-writes (RYOW) | Range scan on `(channel_id, client_sent_at DESC, id DESC) LIMIT 50` joined with `users` |
| W3 | **Compute unread counts across user's channels** | Read | 12% / 250 QPS | < 35 ms | Bounded staleness (< 2 s) / Snapshot | Multi-table join across `memberships`, `channels`, `read_receipts`, and `messages` |
| W4 | **Upsert read receipt (mark channel read)** | Write | 10% / 220 TPS | < 30 ms | Eventual / Monotonic LWW | Upsert on `UNIQUE (channel_id, user_id)` advancing `last_read_message_id` and `last_read_at` |
| W5 | **Edit or soft-delete message (with audit trigger)** | Write | 3% / 40 TPS | < 50 ms | Strong ACID (atomic update + `audit_log` insert) | PK lookup on `messages.id`, trigger writes JSONB before/after snapshot to `audit_log` |
| W6 | **Keyword full-text search across accessible channels** | Read | 4% / 60 QPS | < 120 ms | Eventual (< 5 s) | GIN index scan on `messages.search_vector` scoped by user's `memberships` |
| W7 | **User registration, login & token validation** | Read/Write | 3% / 50 QPS | < 60 ms | Strong (unique email/username, credential integrity) | Unique index lookup on `users.normalized_email` / `normalized_user_name` |
| W8 | **Server & channel creation / membership join-leave** | Write | 2% / 30 TPS | < 60 ms | Strong ACID (server + owner membership atomic) | Multi-table write (`servers`, `memberships`, `channels`) with capacity check |
| W9 | **Toggle emoji reaction & fetch attachment metadata** | Read/Write | 4% / 150 QPS | < 20 ms | Eventual (BASE / CRDT-like set semantics) | Document update by `message_id` in MongoDB (flexible schema, high burst fan-out) |
| W10 | **Broadcast live presence / typing indicator** | Ephemeral Write/Read | 2% DB / 2,000+ WS msgs/s | < 15 ms | Best-effort ephemeral (AP) | SignalR in-memory hub / pub-sub; never persisted to relational WAL |

---

## 2. Ranked Architectural Conflicts

The workload creates competing requirements that cannot all be maximized simultaneously. We rank the four primary conflicts by operational risk to BulbsChat:

### Rank 1 (Critical): Low-Latency Write Throughput vs. Strict Deduplication & Referential Integrity
- **Conflict:** Under mobile reconnects and 3x load bursts (W1), clients resend messages with identical `client_message_id` values and out-of-order timestamps. Enforcing `UNIQUE (channel_id, sender_id, client_message_id)` and validating active server membership on every insert adds index maintenance and cross-table lock overhead—especially in the top 1% Zipf hot channels.
- **Resolution:** Co-locate `messages` and `read_receipts` by `region_code` (and index by `(channel_id, sender_id, client_message_id)`), enforce idempotency natively in PostgreSQL via `ON CONFLICT DO NOTHING`, and reject unindexed secondary indexes that degrade write latency (measured in Phase 3).

### Rank 2 (High): Strong Cross-Site Consistency vs. Regional Availability & Tail Latency
- **Conflict:** Users span three regions (`KHI`, `LHE`, `ISB`). Running synchronous distributed consensus (e.g., global Raft/Paxos or global 2PC) on every chat message inflates p95 latency during cross-city WAN jitter and causes write unavailability if a site drops. Conversely, pure async multi-master risks split-brain duplicate accounts and lost edits.
- **Resolution:** Adopt a **domain-scoped hybrid model**: strong consistency (`CP`) within a shard/region for accounts, memberships, and message persistence via PostgreSQL 17 + Citus + streaming replicas; reserve 2PC strictly for rare cross-shard administrative moves; and keep reactions/presence `AP`/BASE so regional partitions do not stall UI responsiveness.

### Rank 3 (Medium): Real-Time Analytical Unread Counts & Search vs. OLTP Hot-Path Isolation
- **Conflict:** Computing exact unread counts (W3) and full-text search (W6) scans large slices of `messages`, competing for PostgreSQL shared buffers and I/O bandwidth with live SignalR message inserts (W1).
- **Resolution:** Use targeted composite covering indexes (`(channel_id, created_at)`), GIN indexes on stored `tsvector`, and read-replica routing for search/analytics, combined with materialized summaries or keyset pagination to avoid `OFFSET` scans.

### Rank 4 (Medium): Rigid Relational BCNF Governance vs. Flexible Semi-Structured Media/Reactions
- **Conflict:** Core entities (`Users`, `Servers`, `Channels`, `Memberships`, `Messages`, `AuditLog`) require strict foreign keys, triggers, and ACID transactions. However, emoji reactions (unbounded custom emoji sets per message) and rich attachment metadata (EXIF, dimensions, video codecs, preview thumbnails) vary widely across file types and cause sparse columns or costly join tables if forced into strict 3NF.
- **Resolution:** Apply **polyglot persistence**: PostgreSQL 17 + Citus remains the authoritative system of record for relational state and auditability, while MongoDB stores reactions and rich attachment metadata keyed by `message_id` (demonstrated and contrasted in Phase 4).

---

## 3. Weighted Database Comparison Matrix

We evaluate three candidate primary database architectures against BulbsChat's workload, budget (single on-prem Debian host + Docker multi-node lab), and Assignment 4 requirements.

**Scoring Scale:** `1 = Poor`, `2 = Below Average`, `3 = Adequate`, `4 = Strong`, `5 = Excellent`

| Criterion | Weight | PostgreSQL 17 + Citus (Selected Primary) | CockroachDB (Runner-Up) | MongoDB-Only (**Rejected**) |
|---|---:|---:|---:|---:|
| **1. ACID Transactions, Triggers & SQL Expressiveness** (views, SPs, CTEs, FTS, audit triggers) | 25% | **5** (1.25) | **4** (1.00) | **2** (0.50) |
| **2. Distributed Sharding, Co-located Joins & Replication Control** | 20% | **4** (0.80) | **5** (1.00) | **3** (0.60) |
| **3. Resource Efficiency on Single Debian Server / Low RAM Footprint** | 20% | **5** (1.00) | **2** (0.40) | **4** (0.80) |
| **4. Indexing, Query Optimizer Observability & Internals** (`EXPLAIN ANALYZE`, `pageinspect`, isolation levels) | 15% | **5** (0.75) | **3** (0.45) | **3** (0.45) |
| **5. Ecosystem Fit with .NET 10 / EF Core 10 & Ops Simplicity** | 10% | **5** (0.50) | **3** (0.30) | **3** (0.30) |
| **6. Flexible Schema for Semi-Structured Reactions & Media Metadata** | 10% | **4** (0.40) | **3** (0.30) | **5** (0.50) |
| **Weighted Total (Max 5.00)** | **100%** | **4.70** | **3.45** | **3.15** |

### Selection & Rejection Rationale
- **Selected: PostgreSQL 17 + Citus (paired with MongoDB for reactions/attachment metadata in Phase 4).**  
  PostgreSQL 17 provides native BCNF enforcement, triggers (`audit_log`), stored procedures, `tsvector` full-text search, `pageinspect` B-Tree internals, true `SERIALIZABLE` / `REPEATABLE READ` / `READ COMMITTED` demonstrations, and first-class `Npgsql.EntityFrameworkCore.PostgreSQL` 10 support. Citus adds horizontal sharding across our 3 regional sites (`KHI`, `LHE`, `ISB`), co-located joins (`Messages` + `ReadReceipts`), and streaming replica failover within a modest Debian RAM budget.
- **Runner-Up: CockroachDB (3.45).**  
  Strong global Raft consensus and automatic rebalancing, but high memory/CPU overhead when running 3+ nodes on a single Debian host, limited support for PostgreSQL triggers/stored procedures/extensions (`pageinspect`), and mandatory `SERIALIZABLE` isolation prevents demonstrating PostgreSQL's full ANSI isolation anomaly matrix.
- **Explicitly Rejected: MongoDB-Only (3.15).**  
  Rejected as the sole datastore because:
  1. **Relational Integrity & Unread Counts:** Enforcing `Users -> Memberships -> Channels -> Messages -> ReadReceipts` without native foreign keys or database-level audit triggers pushes referential integrity into application code, risking orphaned records under concurrent deletes.
  2. **Multi-Document Transaction Overhead:** Cross-collection ACID transactions (e.g., atomic server creation + owner membership + audit logging) incur significant write amplification and lock contention compared to PostgreSQL.
  3. **Analytical & Relational Querying:** Computing per-user unread counts across dozens of joined channels via `$lookup` pipelines is slower and far harder to optimize than co-located SQL joins with covering B-Tree indexes.  
  *MongoDB is instead retained strictly where document flexibility shines (reactions and rich attachment metadata in Phase 4).*

---

## 4. CAP / PACELC & BASE Placement per Domain

Under network partitions (**P**), distributed systems must choose between Consistency (**C**) and Availability (**A**); during normal operation (**E**), they trade Latency (**L**) against Consistency (**C**). BulbsChat assigns each domain intentionally:

| Domain | Classification | PACELC Profile | Primary Store | Rationale & Partition Behavior |
|---|---|---|---|---|
| **Accounts & Auth** (`users`, `memberships`) | **CP (ACID)** | `PC / EC` | PostgreSQL 17 (Reference / Coordinator) | Duplicate emails, stale password hashes, or revoked memberships are security bugs. Reject registration/role mutations during a coordinator partition rather than allowing split-brain accounts. |
| **Messages** (`messages`, `audit_log`) | **CP per Shard (ACID)** | `PC / EC` | PostgreSQL 17 + Citus (Sharded by `region_code`) | Users expect strict message durability, idempotent deduplication (`client_message_id`), and audited edits/deletes. Writes require the owning regional primary; if a worker fails, streaming replica promotion restores CP availability within RTO. |
| **Read Receipts** (`read_receipts`) | **BASE / Tunable AP** | `PA / EL` | PostgreSQL 17 + Citus (Derived fragment co-located with `messages`) | Read pointers are monotonic watermarks (`last_read_at`). A brief 1–2 s lag in unread badge counts is harmless; clients retry idempotent upserts if a write fails, preserving eventual convergence without blocking chat delivery. |
| **Reactions** (emoji counts & user lists) | **BASE (AP)** | `PA / EL` | MongoDB (Phase 4) | High-burst, low-criticality fan-out (hundreds of clicks on an announcement). Eventual consistency with idempotent `$addToSet`/`$pull` updates keeps latency < 20 ms without touching PostgreSQL locks. |
| **Presence & Typing** (online/offline, "is typing...") | **Pure AP / Ephemeral** | `PA / EL` | SignalR Hub Memory (Non-durable) | Stale presence expires in seconds via heartbeat TTL. Persisting presence to disk would waste WAL I/O; dropping presence updates during a partition never corrupts durable chat history. |
