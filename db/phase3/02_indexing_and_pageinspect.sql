-- =============================================================================
-- BulbsChat – Phase 3: B-Tree vs Hash Indexing, pageinspect Internals &
-- Rejected Index Write-Overhead Measurement
-- =============================================================================

\timing on
\pset pager off

CREATE EXTENSION IF NOT EXISTS pageinspect;

DROP INDEX IF EXISTS idx_p3_btree_client_msg_id;
DROP INDEX IF EXISTS idx_p3_hash_client_msg_id;
DROP INDEX IF EXISTS idx_p3_rejected_wide_messages;

-- Pattern 1: B-Tree on (channel_id, client_sent_at DESC, id DESC) [already idx_messages_channel_timeline]
-- Pattern 2: B-Tree on (sender_id, client_sent_at DESC) [idx_p3_messages_sender_sent]
-- Pattern 3: B-Tree vs Hash on equality-only lookup key (client_message_id)
CREATE INDEX idx_p3_btree_client_msg_id ON messages USING btree (client_message_id);
CREATE INDEX idx_p3_hash_client_msg_id  ON messages USING hash  (client_message_id);

ANALYZE messages;

\echo '========================================================================='
\echo '1. B-TREE VS HASH COMPARISON (EQUALITY LOOKUP & SIZE)'
\echo '========================================================================='
SELECT
    indexrelid::regclass AS index_name,
    pg_size_pretty(pg_relation_size(indexrelid)) AS index_size,
    pg_relation_size(indexrelid) AS bytes
FROM pg_index
WHERE indexrelid::regclass::text IN (
    'idx_messages_channel_timeline',
    'idx_p3_messages_sender_sent',
    'idx_p3_btree_client_msg_id',
    'idx_p3_hash_client_msg_id'
)
ORDER BY bytes DESC;

CREATE TEMP TABLE p3_sample_key AS
SELECT client_message_id FROM messages LIMIT 1;

\echo '--- Equality lookup using Hash Index (forcing hash comparison) ---'
SET enable_bitmapscan = off;
DROP INDEX idx_p3_btree_client_msg_id;
EXPLAIN (ANALYZE, BUFFERS)
SELECT id, channel_id, content FROM messages
WHERE client_message_id = (SELECT client_message_id FROM p3_sample_key);

\echo '--- Equality lookup using B-Tree Index ---'
CREATE INDEX idx_p3_btree_client_msg_id ON messages USING btree (client_message_id);
DROP INDEX idx_p3_hash_client_msg_id;
EXPLAIN (ANALYZE, BUFFERS)
SELECT id, channel_id, content FROM messages
WHERE client_message_id = (SELECT client_message_id FROM p3_sample_key);
RESET enable_bitmapscan;

\echo '========================================================================='
\echo '2. B-TREE HEIGHT & FAN-OUT INSPECTION WITH pageinspect'
\echo '========================================================================='
WITH meta AS (
    SELECT 'idx_messages_channel_timeline' AS idx_name, (bt_metap('idx_messages_channel_timeline')).*
    UNION ALL
    SELECT 'idx_p3_messages_sender_sent', (bt_metap('idx_p3_messages_sender_sent')).*
    UNION ALL
    SELECT 'idx_p3_btree_client_msg_id', (bt_metap('idx_p3_btree_client_msg_id')).*
)
SELECT
    idx_name,
    level + 1 AS tree_height,
    root AS root_blkno,
    fastroot,
    pg_size_pretty(pg_relation_size(idx_name::regclass)) AS index_size
FROM meta;

\echo '--- Root & Sample Internal/Leaf Page Stats (Fan-out Calculation) ---'
SELECT
    'idx_messages_channel_timeline (root)' AS page_desc,
    blkno, type, live_items, dead_items, avg_item_size, free_size
FROM bt_page_stats('idx_messages_channel_timeline', (SELECT root FROM bt_metap('idx_messages_channel_timeline')))
UNION ALL
SELECT
    'idx_messages_channel_timeline (leaf #1)',
    blkno, type, live_items, dead_items, avg_item_size, free_size
FROM bt_page_stats('idx_messages_channel_timeline', 1)
UNION ALL
SELECT
    'idx_p3_btree_client_msg_id (root)',
    blkno, type, live_items, dead_items, avg_item_size, free_size
FROM bt_page_stats('idx_p3_btree_client_msg_id', (SELECT root FROM bt_metap('idx_p3_btree_client_msg_id')))
UNION ALL
SELECT
    'idx_p3_btree_client_msg_id (leaf #1)',
    blkno, type, live_items, dead_items, avg_item_size, free_size
FROM bt_page_stats('idx_p3_btree_client_msg_id', 1);

\echo '========================================================================='
\echo '3. REJECTED INDEX BENCHMARK (MEASURED INSERT OVERHEAD)'
\echo '========================================================================='
-- Candidate rejected index: wide low-selectivity composite + expression index
-- on (region_code, is_deleted, lower(content), created_at) that bloats WAL & write latency.

CREATE TEMP TABLE bench_insert_staging (
    channel_id UUID,
    sender_id UUID,
    region_code VARCHAR(20),
    content TEXT
);

INSERT INTO bench_insert_staging (channel_id, sender_id, region_code, content)
SELECT
    m.channel_id,
    m.sender_id,
    m.region_code,
    'Rejected index benchmark payload #' || gs::text || ' testing write amplification'
FROM generate_series(1, 5000) gs
CROSS JOIN LATERAL (
    SELECT channel_id, sender_id, region_code FROM messages LIMIT 1
) m;

\echo '--- Baseline 5,000 inserts WITHOUT rejected index ---'
DO $$
DECLARE
    v_start TIMESTAMPTZ := clock_timestamp();
    v_ms    NUMERIC;
BEGIN
    INSERT INTO messages (channel_id, sender_id, client_message_id, region_code, content)
    SELECT channel_id, sender_id, gen_random_uuid(), region_code, content
    FROM bench_insert_staging;

    v_ms := EXTRACT(EPOCH FROM (clock_timestamp() - v_start)) * 1000;
    RAISE NOTICE 'Baseline 5,000 inserts WITHOUT rejected index: % ms', ROUND(v_ms, 2);
END;
$$;

-- Create the bloated rejected index
CREATE INDEX idx_p3_rejected_wide_messages
    ON messages (region_code, is_deleted, lower(left(content, 120)), created_at DESC, sender_id);

SELECT pg_size_pretty(pg_relation_size('idx_p3_rejected_wide_messages')) AS rejected_index_size;

\echo '--- 5,000 inserts WITH rejected wide index ---'
DO $$
DECLARE
    v_start TIMESTAMPTZ := clock_timestamp();
    v_ms    NUMERIC;
BEGIN
    INSERT INTO messages (channel_id, sender_id, client_message_id, region_code, content)
    SELECT channel_id, sender_id, gen_random_uuid(), region_code, content
    FROM bench_insert_staging;

    v_ms := EXTRACT(EPOCH FROM (clock_timestamp() - v_start)) * 1000;
    RAISE NOTICE '5,000 inserts WITH rejected wide index: % ms', ROUND(v_ms, 2);
END;
$$;

-- Ensure FK reverse-lookup indexes exist so cleanup deletes never trigger Seq Scans
CREATE INDEX IF NOT EXISTS idx_read_receipts_last_msg ON read_receipts (last_read_message_id) WHERE last_read_message_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_messages_reply_to ON messages (reply_to_message_id) WHERE reply_to_message_id IS NOT NULL;

-- Clean up benchmark rows and drop the rejected index!
ALTER TABLE messages DISABLE TRIGGER trg_messages_audit_changes;
DELETE FROM messages WHERE content LIKE 'Rejected index benchmark payload #%';
ALTER TABLE messages ENABLE TRIGGER trg_messages_audit_changes;
DROP INDEX idx_p3_rejected_wide_messages;
\echo 'Rejected index dropped after measuring write amplification cost.'
