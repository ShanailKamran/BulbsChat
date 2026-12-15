# Part 1 & Part 2 – ER Diagram, Normalization Proof & System Architecture

**Project:** BulbsChat  
**Team:** Taha Aleem (`03-134232-103`), Shanail Kamran (`03-134232-079`)  
**Diagrams Lead:** Shanail Kamran (`03-134232-079`)

---

## 1. Entity-Relationship (ER) Diagram (8 Core BCNF Entities)

```mermaid
erDiagram
    USERS {
        uuid id PK
        varchar user_name UK
        varchar normalized_user_name UK
        varchar email UK
        varchar normalized_email UK
        boolean email_confirmed
        text password_hash
        text security_stamp
        text concurrency_stamp
        varchar display_name
        text avatar_url
        varchar status_text
        varchar home_region "KHI | LHE | ISB"
        boolean is_active
        timestamptz created_at
        timestamptz updated_at
    }

    SERVERS {
        uuid id PK
        varchar name
        varchar slug UK
        text description
        uuid owner_id FK
        varchar region_code "KHI | LHE | ISB"
        boolean is_public
        integer max_members
        timestamptz created_at
        timestamptz updated_at
    }

    CHANNELS {
        uuid id PK
        uuid server_id FK "NULL for DM"
        varchar name
        varchar topic
        varchar channel_type "text | announcement | dm"
        varchar region_code "KHI | LHE | ISB"
        boolean is_private
        uuid dm_user_a_id FK "NULL for server channel"
        uuid dm_user_b_id FK "NULL for server channel"
        uuid created_by FK
        timestamptz created_at
        timestamptz last_message_at
    }

    MEMBERSHIPS {
        uuid id PK
        uuid server_id FK
        uuid user_id FK
        varchar role "owner | admin | moderator | member"
        varchar nickname
        boolean is_muted
        timestamptz joined_at
    }

    MESSAGES {
        uuid id PK
        uuid channel_id FK
        uuid sender_id FK
        uuid client_message_id "Idempotency key"
        varchar region_code "KHI | LHE | ISB"
        text content
        uuid reply_to_message_id FK "Self-FK"
        timestamptz client_sent_at
        timestamptz created_at
        timestamptz edited_at
        boolean is_deleted
        timestamptz deleted_at
        tsvector search_vector "Generated stored"
    }

    READ_RECEIPTS {
        uuid id PK
        uuid channel_id FK
        uuid user_id FK
        uuid last_read_message_id FK
        varchar region_code "KHI | LHE | ISB"
        timestamptz last_read_at
    }

    ATTACHMENTS {
        uuid id PK
        uuid message_id FK
        uuid uploaded_by FK
        varchar file_name
        varchar content_type
        bigint file_size_bytes
        text storage_url
        char checksum_sha256
        timestamptz created_at
    }

    AUDIT_LOG {
        bigserial id PK
        varchar entity_name
        uuid entity_id
        varchar action "INSERT | UPDATE | SOFT_DELETE | DELETE"
        uuid actor_id FK
        jsonb old_data
        jsonb new_data
        timestamptz occurred_at
    }

    USERS ||--o{ SERVERS : "owns (owner_id)"
    USERS ||--o{ MEMBERSHIPS : "joins"
    SERVERS ||--o{ MEMBERSHIPS : "has members"
    SERVERS ||--o{ CHANNELS : "contains (server_id)"
    USERS ||--o{ CHANNELS : "creates (created_by)"
    CHANNELS ||--o{ MESSAGES : "contains"
    USERS ||--o{ MESSAGES : "sends (sender_id)"
    MESSAGES ||--o{ MESSAGES : "replies to (reply_to_message_id)"
    CHANNELS ||--o{ READ_RECEIPTS : "tracks reads"
    USERS ||--o{ READ_RECEIPTS : "has read pointer"
    MESSAGES |o--o{ READ_RECEIPTS : "last_read_message_id"
    MESSAGES ||--o{ ATTACHMENTS : "has files"
    USERS ||--o{ ATTACHMENTS : "uploads"
    USERS |o--o{ AUDIT_LOG : "actor_id"
```

---

## 2. 3NF / BCNF Normalization Verification

Every table in `db/01_schema.sql` satisfies **Boyce-Codd Normal Form (BCNF)**: for every non-trivial functional dependency $X \to Y$, $X$ is a superkey of the relation.

| Table | Candidate Keys | Non-Trivial Functional Dependencies | BCNF Justification |
|---|---|---|---|
| `users` | `{id}`, `{user_name}`, `{normalized_user_name}`, `{email}`, `{normalized_email}` | Each candidate key determines all profile & Identity columns | No partial or transitive dependencies. Normalized lookup columns are deterministic functions of unique keys, each itself a candidate key. |
| `servers` | `{id}`, `{slug}` | `id -> {name, slug, description, owner_id, region_code, is_public, max_members, created_at, updated_at}`; `slug -> id` | Owner attributes live in `users`, not duplicated here. |
| `channels` | `{id}`, `{server_id, lower(name)}` (server channels), `{dm_user_a_id, dm_user_b_id}` (DMs) | `id -> all columns`; `(dm_user_a_id, dm_user_b_id) -> id` | `region_code` is retained explicitly as the Citus distribution/routing key and checked against domain values; server details stay in `servers`. |
| `memberships` | `{id}`, `{server_id, user_id}` | `id -> {server_id, user_id, role, nickname, is_muted, joined_at}`; `(server_id, user_id) -> id` | Resolves M:N between `users` and `servers` with membership-scoped attributes only (`role`, `nickname`, `is_muted`). |
| `messages` | `{id}`, `{channel_id, sender_id, client_message_id}` | `id -> all columns`; `(channel_id, sender_id, client_message_id) -> id` | `search_vector` is a PostgreSQL `GENERATED ALWAYS AS (...) STORED` column derived strictly from `content` (eliminates update anomalies). Sender profile stays in `users`. |
| `read_receipts` | `{id}`, `{channel_id, user_id}` | `id -> {channel_id, user_id, last_read_message_id, region_code, last_read_at}`; `(channel_id, user_id) -> id` | One monotonic read pointer per `(channel_id, user_id)`; no message body or channel metadata duplicated. |
| `attachments` | `{id}` | `id -> {message_id, uploaded_by, file_name, content_type, file_size_bytes, storage_url, checksum_sha256, created_at}` | Multiple attachments per message without repeating groups (1NF) and zero transitive dependencies. |
| `audit_log` | `{id}` | `id -> {entity_name, entity_id, action, actor_id, old_data, new_data, occurred_at}` | Append-only forensic snapshot table; JSONB payloads are immutable historical records, not live relational attributes. |

---

## 3. System Architecture Diagram (End-to-End Target Across Phases 1–6)

```mermaid
flowchart TB
    subgraph Clients["Clients (Phase 2 & Phase 6)"]
        WebPC["Desktop Browser<br/>(Windows / Linux)"]
        Mobile["Mobile Devices<br/>(Android / iOS)"]
        LoadBot["BulbsChat.LoadTest<br/>(.NET SignalR Bot)"]
    end

    subgraph Edge["Debian Server Edge (Phase 5)"]
        Caddy["Caddy Reverse Proxy<br/>Auto-HTTPS (TLS) + WebSockets"]
    end

    subgraph AppTier["Application Tier (.NET 10 / systemd)"]
        WebApp["BulbsChat.Web<br/>ASP.NET Core Razor Pages<br/>ASP.NET Core Identity<br/>SignalR Real-Time Hub<br/>/health Endpoint"]
        DataLib["BulbsChat.Data<br/>EF Core 10 + Npgsql"]
    end

    subgraph DataTier["Polyglot Data Tier (Phases 1, 3, 4)"]
        subgraph Citus["PostgreSQL 17 + Citus 3-Site Cluster"]
            Coord["Coordinator (Karachi - KHI)<br/>+ Streaming Replica"]
            Worker1["Worker 1 (Lahore - LHE)<br/>+ Streaming Replica"]
            Worker2["Worker 2 (Islamabad - ISB)<br/>+ Streaming Replica"]
        end
        Mongo["MongoDB<br/>Reactions & Rich Attachment Metadata"]
    end

    subgraph CICD["CI/CD & Backups (Phase 5)"]
        GitHub["Private GitHub Repo<br/>(Owner: Taha Aleem)<br/>PRs from Shanail & Taha"]
        GHA["GitHub Actions ci.yml<br/>(Build & Test)"]
        Runner["Self-Hosted Runner<br/>(Debian non-root systemd)<br/>deploy.yml + Rollback"]
        Backups["Nightly Backup Cron<br/>pg_basebackup / pg_dump + WAL"]
    end

    WebPC -->|HTTPS / WSS| Caddy
    Mobile -->|HTTPS / WSS| Caddy
    LoadBot -->|HTTPS / WSS| Caddy
    Caddy -->|HTTP / WS Proxy| WebApp
    WebApp --> DataLib
    DataLib -->|SQL / EF Core| Coord
    Coord --> Worker1
    Coord --> Worker2
    WebApp -->|Document API| Mongo

    GitHub --> GHA
    GitHub -->|Push to main| Runner
    Runner -->|Publish + Migrate + Restart| WebApp
    Backups -->|Archive| Coord
```
