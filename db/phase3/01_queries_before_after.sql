-- =============================================================================
-- BulbsChat – Phase 3: Query Tuning (5 Query Classes, Before & After)
-- Covers: Join (Q1), Aggregation (Q2), Subquery (Q3), Top-N (Q4), Range (Q5)
-- Includes 2+ optimizations per query, non-index optimizations (Query Rewrite,
-- Materialized View, Range Partitioning), and Stale vs Updated Statistics.
-- =============================================================================

\timing on
\pset pager off

-- Clean any previous Phase 3 tuning objects so BEFORE numbers are genuine
DROP MATERIALIZED VIEW IF EXISTS mv_server_channel_daily_stats;
DROP TABLE IF EXISTS messages_partitioned CASCADE;
DROP INDEX IF EXISTS idx_p3_messages_sender_sent;
DROP INDEX IF EXISTS idx_p3_messages_channel_created_inc;
DROP INDEX IF EXISTS idx_p3_read_receipts_user_ch;
DROP INDEX IF EXISTS idx_p3_attachments_msg_bytes;
DROP INDEX IF EXISTS idx_p3_messages_sent_at;

-- Capture a representative active channel & user for deterministic plans
CREATE TEMP TABLE p3_params AS
SELECT
    (SELECT channel_id FROM messages GROUP BY channel_id ORDER BY COUNT(*) DESC LIMIT 1) AS hot_channel_id,
    (SELECT sender_id  FROM messages GROUP BY sender_id  ORDER BY COUNT(*) DESC LIMIT 1) AS active_user_id,
    (SELECT server_id  FROM channels WHERE server_id IS NOT NULL GROUP BY server_id ORDER BY COUNT(*) DESC LIMIT 1) AS top_server_id;

\echo '========================================================================='
\echo 'SECTION A: STALE VS UPDATED STATISTICS DEMO'
\echo '========================================================================='
-- Simulate stale planner stats by resetting stats on messages, then comparing plan
SELECT pg_stat_reset_single_table_counters('messages'::regclass);

\echo '--- Plan BEFORE ANALYZE (potentially stale stats) ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT COUNT(*) FROM messages
WHERE region_code = 'KHI'
  AND client_sent_at >= NOW() - INTERVAL '7 days';

ANALYZE users;
ANALYZE servers;
ANALYZE channels;
ANALYZE memberships;
ANALYZE messages;
ANALYZE read_receipts;
ANALYZE attachments;
ANALYZE audit_log;

\echo '--- Plan AFTER ANALYZE (fresh planner statistics) ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT COUNT(*) FROM messages
WHERE region_code = 'KHI'
  AND client_sent_at >= NOW() - INTERVAL '7 days';

\echo '========================================================================='
\echo 'SECTION B: BASELINE (BEFORE TUNING) – 5 QUERY CLASSES'
\echo '========================================================================='

\echo '--- Q1 (JOIN) BEFORE ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT m.id, u.display_name, c.name AS channel_name, m.client_sent_at, m.content
FROM messages m
JOIN users u ON u.id = m.sender_id
JOIN channels c ON c.id = m.channel_id
WHERE m.sender_id = (SELECT active_user_id FROM p3_params)
  AND m.is_deleted = FALSE
ORDER BY m.client_sent_at DESC
LIMIT 50;

\echo '--- Q2 (AGGREGATION) BEFORE ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT s.name AS server_name,
       date_trunc('day', m.client_sent_at) AS msg_day,
       COUNT(m.id) AS total_messages,
       COUNT(DISTINCT m.sender_id) AS unique_senders
FROM messages m
JOIN channels c ON c.id = m.channel_id
JOIN servers s ON s.id = c.server_id
WHERE m.is_deleted = FALSE
  AND m.client_sent_at >= NOW() - INTERVAL '30 days'
GROUP BY s.name, date_trunc('day', m.client_sent_at)
ORDER BY msg_day DESC, total_messages DESC
LIMIT 25;

\echo '--- Q3 (CORRELATED SUBQUERY) BEFORE ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT c.id, c.name,
       (SELECT COUNT(*)
          FROM messages m
         WHERE m.channel_id = c.id
           AND m.is_deleted = FALSE
           AND m.created_at > COALESCE(
               (SELECT rr.last_read_at
                  FROM read_receipts rr
                 WHERE rr.channel_id = c.id
                   AND rr.user_id = (SELECT active_user_id FROM p3_params)),
               '-infinity'::timestamptz
           )
       ) AS unread_count
FROM channels c
WHERE c.server_id IN (
    SELECT mb.server_id
      FROM memberships mb
     WHERE mb.user_id = (SELECT active_user_id FROM p3_params)
);

\echo '--- Q4 (TOP-N HOT CHANNELS WITH ATTACHMENTS) BEFORE ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT c.id, c.name, s.name AS server_name,
       COUNT(m.id) AS msg_count,
       COALESCE(SUM(a.file_size_bytes), 0) AS total_attachment_bytes
FROM channels c
JOIN servers s ON s.id = c.server_id
JOIN messages m ON m.channel_id = c.id AND m.is_deleted = FALSE
LEFT JOIN attachments a ON a.message_id = m.id
GROUP BY c.id, c.name, s.name
ORDER BY msg_count DESC
LIMIT 10;

\echo '--- Q5 (TIME-RANGE SCAN) BEFORE ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT region_code, COUNT(*) AS msg_count, MIN(client_sent_at) AS first_ts, MAX(client_sent_at) AS last_ts
FROM messages
WHERE client_sent_at >= NOW() - INTERVAL '14 days'
  AND client_sent_at <  NOW() - INTERVAL '7 days'
  AND is_deleted = FALSE
GROUP BY region_code;

\echo '========================================================================='
\echo 'SECTION C: APPLYING TUNING (INDEXES + REWRITE + MATVIEW + PARTITIONING)'
\echo '========================================================================='

-- Optimization 1 (Index): Composite partial index for Q1 (Join on sender timeline)
CREATE INDEX idx_p3_messages_sender_sent
    ON messages (sender_id, client_sent_at DESC)
    WHERE is_deleted = FALSE;

-- Optimization 2 (Index): Covering index for Q3 (Unread counts by channel + created_at)
CREATE INDEX idx_p3_messages_channel_created_inc
    ON messages (channel_id, created_at)
    INCLUDE (sender_id)
    WHERE is_deleted = FALSE;

CREATE INDEX idx_p3_read_receipts_user_ch
    ON read_receipts (user_id, channel_id)
    INCLUDE (last_read_at);

CREATE INDEX idx_p3_attachments_msg_bytes
    ON attachments (message_id)
    INCLUDE (file_size_bytes);

-- Optimization 3 (Non-Index: Materialized View) for Q2 Aggregation & Q4 Top-N
CREATE MATERIALIZED VIEW mv_server_channel_daily_stats AS
SELECT
    s.id AS server_id,
    s.name AS server_name,
    c.id AS channel_id,
    c.name AS channel_name,
    date_trunc('day', m.client_sent_at) AS msg_day,
    COUNT(m.id) AS total_messages,
    COUNT(DISTINCT m.sender_id) AS unique_senders,
    COALESCE(SUM(att.msg_bytes), 0) AS total_attachment_bytes
FROM messages m
JOIN channels c ON c.id = m.channel_id
JOIN servers s ON s.id = c.server_id
LEFT JOIN (
    SELECT message_id, SUM(file_size_bytes) AS msg_bytes
    FROM attachments
    GROUP BY message_id
) att ON att.message_id = m.id
WHERE m.is_deleted = FALSE
GROUP BY s.id, s.name, c.id, c.name, date_trunc('day', m.client_sent_at);

CREATE INDEX idx_mv_stats_day_msgs ON mv_server_channel_daily_stats (msg_day DESC, total_messages DESC);
CREATE INDEX idx_mv_stats_channel ON mv_server_channel_daily_stats (channel_id, server_name, channel_name);

-- Optimization 4 (Non-Index: Declarative Range Partitioning) for Q5 Time-Range Scans
CREATE TABLE messages_partitioned (
    id              UUID NOT NULL,
    channel_id      UUID NOT NULL,
    sender_id       UUID NOT NULL,
    region_code     VARCHAR(20) NOT NULL,
    client_sent_at  TIMESTAMPTZ NOT NULL,
    is_deleted      BOOLEAN NOT NULL,
    PRIMARY KEY (id, client_sent_at)
) PARTITION BY RANGE (client_sent_at);

DO $$
DECLARE
    v_t30 TIMESTAMPTZ := date_trunc('day', NOW() - INTERVAL '30 days');
    v_t14 TIMESTAMPTZ := date_trunc('day', NOW() - INTERVAL '14 days');
    v_t7  TIMESTAMPTZ := date_trunc('day', NOW() - INTERVAL '7 days');
BEGIN
    EXECUTE format(
        'CREATE TABLE messages_part_older PARTITION OF messages_partitioned FOR VALUES FROM (%L) TO (%L)',
        '2020-01-01 00:00:00+00', v_t30);
    EXECUTE format(
        'CREATE TABLE messages_part_30_14 PARTITION OF messages_partitioned FOR VALUES FROM (%L) TO (%L)',
        v_t30, v_t14);
    EXECUTE format(
        'CREATE TABLE messages_part_14_7 PARTITION OF messages_partitioned FOR VALUES FROM (%L) TO (%L)',
        v_t14, v_t7);
    EXECUTE format(
        'CREATE TABLE messages_part_recent PARTITION OF messages_partitioned FOR VALUES FROM (%L) TO (%L)',
        v_t7, '2035-01-01 00:00:00+00');
END;
$$;

INSERT INTO messages_partitioned (id, channel_id, sender_id, region_code, client_sent_at, is_deleted)
SELECT id, channel_id, sender_id, region_code, client_sent_at, is_deleted
FROM messages;

CREATE INDEX idx_p3_messages_part_sent_region
    ON messages_partitioned (client_sent_at, region_code)
    WHERE is_deleted = FALSE;

ANALYZE messages;
ANALYZE read_receipts;
ANALYZE attachments;
ANALYZE mv_server_channel_daily_stats;
ANALYZE messages_partitioned;

\echo '========================================================================='
\echo 'SECTION D: AFTER TUNING – 5 QUERY CLASSES'
\echo '========================================================================='

\echo '--- Q1 (JOIN) AFTER (Index + Rewritten Top-N Subquery Pushdown) ---'
EXPLAIN (ANALYZE, BUFFERS)
WITH top_msgs AS (
    SELECT m.id, m.sender_id, m.channel_id, m.client_sent_at, m.content
    FROM messages m
    WHERE m.sender_id = (SELECT active_user_id FROM p3_params)
      AND m.is_deleted = FALSE
    ORDER BY m.client_sent_at DESC
    LIMIT 50
)
SELECT tm.id, u.display_name, c.name AS channel_name, tm.client_sent_at, tm.content
FROM top_msgs tm
JOIN users u ON u.id = tm.sender_id
JOIN channels c ON c.id = tm.channel_id
ORDER BY tm.client_sent_at DESC;

\echo '--- Q2 (AGGREGATION) AFTER (Materialized View + Composite Index) ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT server_name,
       msg_day,
       SUM(total_messages) AS total_messages,
       SUM(unique_senders) AS unique_senders_approx
FROM mv_server_channel_daily_stats
WHERE msg_day >= NOW() - INTERVAL '30 days'
GROUP BY server_name, msg_day
ORDER BY msg_day DESC, total_messages DESC
LIMIT 25;

\echo '--- Q3 (SUBQUERY -> JOIN REWRITE + COVERING INDEXES) AFTER ---'
EXPLAIN (ANALYZE, BUFFERS)
WITH user_channels AS (
    SELECT c.id AS channel_id, c.name, COALESCE(rr.last_read_at, '-infinity'::timestamptz) AS cutoff
    FROM memberships mb
    JOIN channels c ON c.server_id = mb.server_id
    LEFT JOIN read_receipts rr
           ON rr.channel_id = c.id
          AND rr.user_id = mb.user_id
    WHERE mb.user_id = (SELECT active_user_id FROM p3_params)
)
SELECT uc.channel_id, uc.name, COUNT(m.id) AS unread_count
FROM user_channels uc
LEFT JOIN messages m
       ON m.channel_id = uc.channel_id
      AND m.is_deleted = FALSE
      AND m.created_at > uc.cutoff
GROUP BY uc.channel_id, uc.name;

\echo '--- Q4 (TOP-N) AFTER (Materialized View + Pre-Aggregated Attachments) ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT channel_id, channel_name, server_name,
       SUM(total_messages) AS msg_count,
       SUM(total_attachment_bytes) AS total_attachment_bytes
FROM mv_server_channel_daily_stats
GROUP BY channel_id, channel_name, server_name
ORDER BY msg_count DESC
LIMIT 10;

\echo '--- Q5 (RANGE SCAN) AFTER (Declarative Partition Pruning + Local Index) ---'
EXPLAIN (ANALYZE, BUFFERS)
SELECT region_code, COUNT(*) AS msg_count, MIN(client_sent_at) AS first_ts, MAX(client_sent_at) AS last_ts
FROM messages_partitioned
WHERE client_sent_at >= NOW() - INTERVAL '14 days'
  AND client_sent_at <  NOW() - INTERVAL '7 days'
  AND is_deleted = FALSE
GROUP BY region_code;
