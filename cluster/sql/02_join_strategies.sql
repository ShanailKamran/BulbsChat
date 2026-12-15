-- =============================================================================
-- BulbsChat – Phase 4: 3-Site Distributed Join Strategy Comparison
-- Compares:
--   1. Broadcast Join  (distributed messages_dist JOIN reference channels_ref)
--   2. Co-located Join (distributed messages_dist JOIN co-located read_receipts_dist)
--   3. Repartition Join (messages_dist [region_code] JOIN user_activity_dist [user_id])
-- =============================================================================

\timing on
\pset pager off

\echo '========================================================================='
\echo 'STRATEGY 1: BROADCAST JOIN (Distributed Table + Reference Table)'
\echo '========================================================================='
EXPLAIN (ANALYZE, BUFFERS)
SELECT
    m.region_code,
    c.server_name,
    COUNT(*) AS total_messages
FROM messages_dist m
JOIN channels_ref c ON c.channel_id = m.channel_id
GROUP BY m.region_code, c.server_name
ORDER BY total_messages DESC
LIMIT 15;

\echo '========================================================================='
\echo 'STRATEGY 2: CO-LOCATED JOIN (Messages + Derived ReadReceipts on region_code)'
\echo '========================================================================='
EXPLAIN (ANALYZE, BUFFERS)
SELECT
    m.region_code,
    COUNT(*) AS unread_pairs
FROM messages_dist m
JOIN read_receipts_dist r
  ON r.region_code = m.region_code
 AND r.channel_id  = m.channel_id
 AND r.user_id     = m.sender_id
WHERE m.message_id > r.last_read_message_id
GROUP BY m.region_code
ORDER BY m.region_code;

\echo '========================================================================='
\echo 'STRATEGY 3: REPARTITION JOIN (messages_dist [region_code] JOIN user_activity_dist [user_id])'
\echo '========================================================================='
SET citus.enable_repartition_joins = on;
EXPLAIN (ANALYZE, BUFFERS)
SELECT
    m.region_code,
    COUNT(m.message_id) AS messages_sent,
    ROUND(AVG(ua.total_sessions), 1) AS avg_sender_sessions
FROM messages_dist m
JOIN user_activity_dist ua ON ua.user_id = m.sender_id
GROUP BY m.region_code
ORDER BY m.region_code;
RESET citus.enable_repartition_joins;
