-- =============================================================================
-- BulbsChat – Phase 1 Advanced Queries (6 Queries)
-- Demonstrates JOINs, window functions, LATERAL subqueries, full-text search,
-- time-series gap filling, GROUPING SETS/ROLLUP, and JSONB audit forensics.
-- =============================================================================

-- -----------------------------------------------------------------------------
-- Query 1: Top Active Channels per Server (JOIN + Window Function DENSE_RANK + Share %)
-- -----------------------------------------------------------------------------
WITH channel_counts AS (
    SELECT
        s.id AS server_id,
        s.name AS server_name,
        c.id AS channel_id,
        c.name AS channel_name,
        COUNT(m.id) AS message_count
    FROM servers s
    JOIN channels c ON c.server_id = s.id
    LEFT JOIN messages m ON m.channel_id = c.id AND m.is_deleted = FALSE
    GROUP BY s.id, s.name, c.id, c.name
)
SELECT
    server_name,
    channel_name,
    message_count,
    DENSE_RANK() OVER (PARTITION BY server_id ORDER BY message_count DESC) AS channel_rank,
    ROUND(
        100.0 * message_count / NULLIF(SUM(message_count) OVER (PARTITION BY server_id), 0),
        2
    ) AS pct_of_server_messages
FROM channel_counts
ORDER BY server_name, channel_rank, channel_name;

-- -----------------------------------------------------------------------------
-- Query 2: User Inbox Preview (LATERAL Subquery + Unread View)
-- Fetches each accessible channel for Taha Aleem with latest message snippet
-- and unread count.
-- -----------------------------------------------------------------------------
SELECT
    u.channel_id,
    u.channel_name,
    u.channel_type,
    u.unread_count,
    latest.sender_name AS last_sender,
    latest.content     AS last_message_preview,
    latest.client_sent_at
FROM v_user_unread_counts u
LEFT JOIN LATERAL (
    SELECT
        usr.display_name AS sender_name,
        m.content,
        m.client_sent_at
    FROM messages m
    JOIN users usr ON usr.id = m.sender_id
    WHERE m.channel_id = u.channel_id
      AND m.is_deleted = FALSE
    ORDER BY m.client_sent_at DESC, m.id DESC
    LIMIT 1
) latest ON TRUE
WHERE u.user_id = '10000000-0000-0000-0000-000000000001'
ORDER BY latest.client_sent_at DESC NULLS LAST;

-- -----------------------------------------------------------------------------
-- Query 3: Authorized Full-Text Search with Relevance Ranking (ts_rank_cd + GIN)
-- Searches messages matching 'PostgreSQL | BCNF' strictly within channels
-- accessible to Shanail Kamran.
-- -----------------------------------------------------------------------------
WITH query_term AS (
    SELECT websearch_to_tsquery('english', 'PostgreSQL OR BCNF') AS q
)
SELECT
    m.id AS message_id,
    c.name AS channel_name,
    usr.display_name AS sender,
    ts_rank_cd(m.search_vector, qt.q) AS relevance_score,
    m.content,
    m.client_sent_at
FROM messages m
JOIN channels c   ON c.id = m.channel_id
JOIN users usr    ON usr.id = m.sender_id
CROSS JOIN query_term qt
WHERE m.is_deleted = FALSE
  AND m.search_vector @@ qt.q
  AND (
      (c.channel_type = 'dm' AND '10000000-0000-0000-0000-000000000002' IN (c.dm_user_a_id, c.dm_user_b_id))
      OR EXISTS (
          SELECT 1
          FROM memberships mb
          WHERE mb.server_id = c.server_id
            AND mb.user_id   = '10000000-0000-0000-0000-000000000002'
      )
  )
ORDER BY relevance_score DESC, m.client_sent_at DESC;

-- -----------------------------------------------------------------------------
-- Query 4: Rolling 7-Day Message Volume & Day-over-Day Delta (generate_series + LAG)
-- -----------------------------------------------------------------------------
WITH calendar AS (
    SELECT generate_series(
        date_trunc('day', NOW() - INTERVAL '6 days'),
        date_trunc('day', NOW()),
        INTERVAL '1 day'
    )::date AS msg_day
),
daily_counts AS (
    SELECT
        cal.msg_day,
        COUNT(m.id) AS messages_sent
    FROM calendar cal
    LEFT JOIN messages m
           ON m.created_at::date = cal.msg_day
          AND m.is_deleted = FALSE
    GROUP BY cal.msg_day
)
SELECT
    msg_day,
    messages_sent,
    LAG(messages_sent, 1, 0) OVER (ORDER BY msg_day) AS prev_day_messages,
    messages_sent - LAG(messages_sent, 1, 0) OVER (ORDER BY msg_day) AS day_over_day_delta,
    SUM(messages_sent) OVER (ORDER BY msg_day ROWS BETWEEN 6 PRECEDING AND CURRENT ROW) AS rolling_7d_total
FROM daily_counts
ORDER BY msg_day;

-- -----------------------------------------------------------------------------
-- Query 5: Attachment Storage Rollup per Server & Channel (ROLLUP + Aggregate)
-- -----------------------------------------------------------------------------
SELECT
    COALESCE(s.name, '[ALL SERVERS / DM]') AS server_name,
    COALESCE(c.name, '[SERVER SUBTOTAL]')  AS channel_name,
    COUNT(a.id)                            AS file_count,
    COALESCE(SUM(a.file_size_bytes), 0)    AS total_bytes,
    ROUND(COALESCE(SUM(a.file_size_bytes), 0) / 1048576.0, 3) AS total_mb
FROM attachments a
JOIN messages m  ON m.id = a.message_id
JOIN channels c  ON c.id = m.channel_id
LEFT JOIN servers s ON s.id = c.server_id
GROUP BY ROLLUP (s.name, c.name)
ORDER BY s.name NULLS LAST, c.name NULLS LAST;

-- -----------------------------------------------------------------------------
-- Query 6: Forensic Audit Trail Report (JSONB Extraction + Multi-table JOIN)
-- Inspects all message edits and deletions captured by trg_messages_audit_changes.
-- -----------------------------------------------------------------------------
SELECT
    al.id                         AS audit_id,
    al.occurred_at,
    al.action,
    usr.display_name              AS actor_name,
    al.entity_id                  AS message_id,
    al.old_data ->> 'content'     AS previous_content,
    al.new_data ->> 'content'     AS updated_content,
    (al.new_data ->> 'is_deleted')::BOOLEAN AS now_deleted
FROM audit_log al
LEFT JOIN users usr ON usr.id = al.actor_id
WHERE al.entity_name = 'messages'
ORDER BY al.occurred_at DESC, al.id DESC;
