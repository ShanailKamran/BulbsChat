# BulbsChat – Project Plan

**Team:** Taha Aleem (03-134232-103), Shanail Kamran (03-134232-079)
**Stack:** .NET 10 · ASP.NET Core Razor Pages · SignalR · EF Core · PostgreSQL 17 + Citus · MongoDB · Debian · Caddy · Docker · GitHub Actions

Phases 1–4 build the app and cover Assignment 4 Parts 1–6. Phase 5 automates deployment. Phase 6 tests the live system and produces the evidence for Part 7 and the viva.

---

## Phase 1 – Foundation and Database Design
*Covers: Part 1 (Architecture), Part 2 (Relational)*

- [x] Create the GitHub repo (private) with `src/`, `db/`, `generator/`, `cluster/`, `tests/`, `docs/` folders and a README skeleton *(https://github.com/ShanailKamran/BulbsChat — private, collaborator `AtLaEhEaM` invited)*
- [x] Create the .NET 10 solution: `BulbsChat.Web` (Razor Pages), `BulbsChat.Data` (EF Core), `BulbsChat.Generator` (console)
- [x] Write the workload table (8+ operations), ranked conflicts (3+) and weighted comparison of PostgreSQL+Citus, CockroachDB and MongoDB-only (one rejected)
- [x] Assign CAP/BASE placement per domain (accounts, messages, receipts, reactions, presence)
- [x] Draw the ER diagram and architecture diagram
- [x] Write the 3NF/BCNF schema: Users, Servers, Channels, Memberships, Messages, ReadReceipts, Attachments, AuditLog
- [x] Write 2 views, 2 stored procedures, 1 function, 2 triggers, 5+ advanced queries, each with a success and a failure test

**Done when:** `docker compose up` starts a single PostgreSQL instance, the schema scripts run cleanly, and all success and failure tests pass.

---

## Phase 2 – Core Chat Application
*Covers: the working system every other part measures*

- [x] User registration and login (ASP.NET Core Identity, hashed passwords)
- [x] Create servers and channels, join and leave, direct messages
- [x] Real-time send and receive with SignalR; load history with paging
- [x] Read receipts, unread counts, edit and delete messages (audited by trigger)
- [x] Idempotency key on every message (client message id) so duplicates are rejected and out-of-order messages are sorted correctly
- [x] Keyword search using PostgreSQL full-text search
- [x] Mobile-friendly layout so the app works on phones in Phase 6

**Done when:** two browsers on the same machine can chat in real time, and resending the same message does not create a duplicate.

---

## Phase 3 – Data, Indexing and Transactions
*Covers: Part 3 (Indexing and optimisation), Part 4 (Transactions)*

- [x] Data generator with seed = group number: 150,000+ messages and 600,000+ rows in total, Zipf skew (top 1% of channels ≈ 40% of messages), 5%+ late, duplicate or out-of-order messages
- [x] 5+ queries (join, aggregation, subquery, top-N, range) with `EXPLAIN ANALYZE` before and after tuning
- [x] Optimizer write-up for 2 queries: relational algebra tree, heuristics, cost-based choices, stale vs updated statistics
- [x] 2+ optimisations per query, at least one that is not an index (rewrite, partitioning, materialized view)
- [x] B-Tree indexes for 3 access patterns vs Hash; index height and fan-out with `pageinspect`; one rejected index with measured insert cost
- [x] ACID demo with COMMIT, ROLLBACK and SAVEPOINT
- [x] 4 transactions with serializable and non-serializable schedules and precedence graphs
- [x] Lost update, dirty read, non-repeatable read and phantom under each isolation level
- [x] A real deadlock with its wait-for graph
- [x] Recovery log exercise: 6+ transactions, checkpoint, crash, redo and undo sets
- [x] Real `pg_basebackup` backup and restore, timed against RPO and RTO targets

**Done when:** every query and transaction script runs from `scripts/` and its output is saved to the evidence folder.

---

## Phase 4 – Distribution, NoSQL and Cluster
*Covers: Part 5 (Distributed), Part 6 (NoSQL and deployment)*

- [x] 3-site Citus cluster in docker-compose: coordinator + 2 workers (Karachi, Lahore, Islamabad), each with a streaming replica
- [x] Horizontal fragments (Messages by region), vertical fragments (Users: profile vs credentials), derived fragments (ReadReceipts follow Messages)
- [x] Replication with N/R/W analysis and measured replication lag
- [x] A 3-site query run with broadcast, co-located and repartition join strategies, compared by time
- [x] Two-phase commit demo, including a failure during commit
- [x] Node-stop (`docker stop`) and network-partition (`docker network disconnect`) tests; failover by promoting a replica
- [x] MongoDB for reactions and attachment metadata: CRUD, 3 queries, embed vs reference
- [x] One case where relational is clearly better (unread counts), comparison of all five data models
- [x] Cost estimate at peak load: on-prem Debian vs cloud VM vs DBaaS vs distributed SQL

**Done when:** the whole cluster starts with one command and the README steps reproduce the results in under 30 minutes.

---

## Phase 5 – Deployment with a GitHub Self-Hosted Runner
*Covers: deployment on the Debian server*

- [ ] Install a GitHub Actions self-hosted runner on the Debian server as a dedicated non-root user, running as a systemd service
- [ ] Keep the repo private: a self-hosted runner on a public repo lets anyone's pull request run code on your server
- [ ] Workflow `ci.yml` (GitHub-hosted runner): restore, build and test on every push and pull request
- [ ] Workflow `deploy.yml` (self-hosted runner): on push to `main`, publish the app, apply EF Core migrations, restart the `bulbschat` systemd service, run a health check on `/health`
- [ ] Store secrets (DB connection string, Mongo URI) in GitHub Actions secrets, never in the repo
- [ ] Caddyfile: domain with automatic HTTPS, reverse proxy to Kestrel, WebSocket support for SignalR
- [ ] Rollback: keep the previous release folder and switch back if the health check fails
- [ ] Nightly backup job (`pg_dump` + WAL archiving) from Phase 3, run by cron or a scheduled workflow

**Done when:** merging a change to `main` deploys it to the live site automatically, and a failed health check rolls back.

---

## Phase 6 – Live Testing: Fake Traffic and Real Devices
*Covers: Part 7 (Integration and defense), viva evidence*

- [ ] Load bot (`BulbsChat.LoadTest`, a .NET console app using the SignalR client): simulated users who log in, join channels and send messages at a set rate, following the same skew as the dataset
- [ ] Run at normal load, then 3x load; record messages per second, p95 delivery latency, CPU, memory and DB connections
- [ ] Inject dirty traffic: duplicate sends, delayed sends and reconnects, and confirm no duplicate rows and correct ordering
- [ ] Live chats from different devices over the Caddy HTTPS address: Windows PC, Android phone, iPhone, a laptop on a different network (mobile data)
- [ ] Check on every device: login, real-time delivery, history, read receipts, reconnect after turning Wi-Fi off and on
- [ ] Kill a worker node during live chat and record what users see and how long recovery takes
- [ ] End-to-end scenario write-up: one message from send to storage to replica to delivery across sites
- [ ] What-if answers from our own measurements: 3x load, site failure, 30% budget cut, regional data residency
- [ ] 5 assumptions and lessons learned; screenshots and logs into the evidence appendix
- [ ] Viva rehearsal: each member runs the live commands for their parts

**Done when:** the final report (max 18 pages), evidence appendix, AI and sources declaration and repo are submitted, and both members can demo the live system.

---

## Task Split

| Phase | Taha Aleem | Shanail Kamran |
|---|---|---|
| 1 | Schema, views, procedures, triggers | Workload table, DB comparison, diagrams |
| 2 | SignalR messaging, idempotency, search | Auth, channels, UI and mobile layout |
| 3 | Data generator, indexing and plans | Transactions, deadlock, recovery log, backup |
| 4 | Citus cluster, fragments, 2PC, failure tests | Replication lag, MongoDB, cost estimate |
| 5 | Runner, deploy workflow, rollback | Caddy, secrets, backup job |
| 6 | Load bot and measurements | Device testing, what-if answers, report |
