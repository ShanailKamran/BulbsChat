-- =============================================================================
-- BulbsChat – Phase 4: Citus 3-Site Topology & Fragmentation Setup
-- Sites: Karachi (Coordinator), Lahore (Worker 1), Islamabad (Worker 2)
-- Demonstrates:
--   1. Vertical Fragmentation: users_profile (ref) vs users_credentials (coord)
--   2. Horizontal Fragmentation: messages_dist (sharded by region_code)
--   3. Derived Fragmentation: read_receipts_dist (co-located with messages_dist)
--   4. Non-colocated table: user_activity_dist (sharded by user_id for repartition join)
-- =============================================================================

\pset pager off
\set ON_ERROR_STOP on

CREATE EXTENSION IF NOT EXISTS citus;

-- Register 3-site cluster nodes (idempotent)
SELECT citus_set_coordinator_host('citus-coord-khi', 5432);

DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM citus_get_active_worker_nodes() WHERE node_name = 'citus-worker-lhe') THEN
        PERFORM citus_add_node('citus-worker-lhe', 5432);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM citus_get_active_worker_nodes() WHERE node_name = 'citus-worker-isb') THEN
        PERFORM citus_add_node('citus-worker-isb', 5432);
    END IF;
END;
$$;

-- Allow coordinator to also hold shards so all 3 sites (KHI, LHE, ISB) participate!
SELECT citus_set_node_property('citus-coord-khi', 5432, 'shouldhaveshards', true);

\echo '=== Active Cluster Nodes (3 Sites: KHI, LHE, ISB) ==='
SELECT nodeid, nodename, nodeport, noderole, shouldhaveshards, isactive
FROM pg_dist_node
ORDER BY nodeid;

-- Clean existing tables for idempotent reruns
DROP VIEW IF EXISTS v_users_reconstructed;
DROP TABLE IF EXISTS read_receipts_dist CASCADE;
DROP TABLE IF EXISTS messages_dist CASCADE;
DROP TABLE IF EXISTS user_activity_dist CASCADE;
DROP TABLE IF EXISTS channels_ref CASCADE;
DROP TABLE IF EXISTS users_profile CASCADE;
DROP TABLE IF EXISTS users_credentials CASCADE;

-- =============================================================================
-- 1. VERTICAL FRAGMENTATION OF USERS (Profile vs Credentials)
-- =============================================================================
-- Fragment V1: Public/chat-hot profile attributes (Reference table replicated to all sites)
CREATE TABLE users_profile (
    user_id       INT PRIMARY KEY,
    user_name     VARCHAR(50) NOT NULL UNIQUE,
    display_name  VARCHAR(100) NOT NULL,
    home_region   VARCHAR(10) NOT NULL CHECK (home_region IN ('KHI', 'LHE', 'ISB')),
    status_text   VARCHAR(160),
    created_at    TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
SELECT create_reference_table('users_profile');

-- Fragment V2: Sensitive credentials kept strictly on Karachi Coordinator (never replicated to workers)
CREATE TABLE users_credentials (
    user_id             INT PRIMARY KEY,
    email               VARCHAR(255) NOT NULL UNIQUE,
    password_hash       TEXT NOT NULL,
    two_factor_enabled  BOOLEAN NOT NULL DEFAULT FALSE,
    security_stamp      TEXT NOT NULL
);

-- Reconstructed view combining both vertical fragments
CREATE VIEW v_users_reconstructed AS
SELECT
    p.user_id,
    p.user_name,
    p.display_name,
    p.home_region,
    c.email,
    c.two_factor_enabled
FROM users_profile p
JOIN users_credentials c ON c.user_id = p.user_id;

-- Reference table for Broadcast Join tests
CREATE TABLE channels_ref (
    channel_id    INT PRIMARY KEY,
    server_name   VARCHAR(80) NOT NULL,
    channel_name  VARCHAR(80) NOT NULL,
    region_code   VARCHAR(10) NOT NULL CHECK (region_code IN ('KHI', 'LHE', 'ISB'))
);
SELECT create_reference_table('channels_ref');

-- =============================================================================
-- 2. HORIZONTAL FRAGMENTATION: MESSAGES BY REGION_CODE
-- =============================================================================
SET citus.shard_count = 6;

CREATE TABLE messages_dist (
    region_code     VARCHAR(10) NOT NULL CHECK (region_code IN ('KHI', 'LHE', 'ISB')),
    message_id      BIGINT NOT NULL,
    channel_id      INT NOT NULL,
    sender_id       INT NOT NULL,
    content         TEXT NOT NULL,
    client_sent_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (region_code, message_id)
);
SELECT create_distributed_table('messages_dist', 'region_code');

-- =============================================================================
-- 3. DERIVED FRAGMENTATION: READ_RECEIPTS CO-LOCATED WITH MESSAGES
-- =============================================================================
CREATE TABLE read_receipts_dist (
    region_code          VARCHAR(10) NOT NULL CHECK (region_code IN ('KHI', 'LHE', 'ISB')),
    channel_id           INT NOT NULL,
    user_id              INT NOT NULL,
    last_read_message_id BIGINT NOT NULL,
    last_read_at         TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (region_code, channel_id, user_id)
);
SELECT create_distributed_table('read_receipts_dist', 'region_code', colocate_with => 'messages_dist');

-- =============================================================================
-- 4. DIFFERENTLY SHARDED TABLE (BY user_id) FOR REPARTITION JOIN BENCHMARK
-- =============================================================================
CREATE TABLE user_activity_dist (
    user_id         INT PRIMARY KEY,
    home_region     VARCHAR(10) NOT NULL,
    total_sessions  INT NOT NULL,
    last_active_at  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
SELECT create_distributed_table('user_activity_dist', 'user_id');

-- =============================================================================
-- 5. SEED DISTRIBUTED DATA ACROSS ALL 3 SITES (KHI, LHE, ISB)
-- =============================================================================
INSERT INTO users_profile (user_id, user_name, display_name, home_region, status_text)
SELECT
    g,
    'user_' || g,
    'Bulbs Member ' || g,
    (ARRAY['KHI', 'LHE', 'ISB'])[1 + (g % 3)],
    'Online'
FROM generate_series(1, 3000) g;

INSERT INTO users_credentials (user_id, email, password_hash, two_factor_enabled, security_stamp)
SELECT
    g,
    'user_' || g || '@bulbschat.local',
    'PBKDF2$Hash$' || md5(g::text),
    (g % 4 = 0),
    md5('stamp-' || g::text)
FROM generate_series(1, 3000) g;

INSERT INTO channels_ref (channel_id, server_name, channel_name, region_code)
SELECT
    g,
    'Server-' || (1 + (g % 10)),
    'channel-' || g,
    (ARRAY['KHI', 'LHE', 'ISB'])[1 + (g % 3)]
FROM generate_series(1, 60) g;

INSERT INTO messages_dist (region_code, message_id, channel_id, sender_id, content, client_sent_at)
SELECT
    (ARRAY['KHI', 'LHE', 'ISB'])[1 + (g % 3)],
    g,
    1 + (g % 60),
    1 + (g % 3000),
    'Distributed regional message #' || g,
    NOW() - ((g % 10080) || ' minutes')::INTERVAL
FROM generate_series(1, 60000) g;

INSERT INTO read_receipts_dist (region_code, channel_id, user_id, last_read_message_id, last_read_at)
SELECT
    (ARRAY['KHI', 'LHE', 'ISB'])[1 + (c % 3)],
    c,
    u,
    (c * 500) + u,
    NOW() - INTERVAL '30 minutes'
FROM generate_series(1, 60) c
CROSS JOIN generate_series(1, 300) u;

INSERT INTO user_activity_dist (user_id, home_region, total_sessions, last_active_at)
SELECT
    g,
    (ARRAY['KHI', 'LHE', 'ISB'])[1 + (g % 3)],
    10 + (g % 250),
    NOW() - ((g % 600) || ' minutes')::INTERVAL
FROM generate_series(1, 3000) g;

ANALYZE;

\echo '=== Shard Placement Across 3 Sites (Karachi, Lahore, Islamabad) ==='
SELECT table_name, nodename, COUNT(*) AS shard_count, SUM(shard_size) AS total_bytes
FROM citus_shards
GROUP BY table_name, nodename
ORDER BY table_name, nodename;

\echo '=== Vertical Fragment Reconstruction Sample ==='
SELECT * FROM v_users_reconstructed ORDER BY user_id LIMIT 5;
