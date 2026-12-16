-- =============================================================================
-- BulbsChat – Phase 1 Views (2 Views)
-- =============================================================================

-- -----------------------------------------------------------------------------
-- View 1: v_channel_activity_summary
-- Summarizes live message volume, active participants, and attachment counts
-- across every server channel and DM channel.
-- -----------------------------------------------------------------------------
CREATE OR REPLACE VIEW v_channel_activity_summary AS
SELECT
    c.id                                                            AS channel_id,
    c.server_id,
    COALESCE(s.name, 'Direct Message')                              AS server_name,
    c.name                                                          AS channel_name,
    c.channel_type,
    c.region_code,
    COUNT(m.id) FILTER (WHERE m.is_deleted = FALSE)                 AS active_message_count,
    COUNT(DISTINCT m.sender_id) FILTER (WHERE m.is_deleted = FALSE) AS unique_senders,
    MAX(m.client_sent_at) FILTER (WHERE m.is_deleted = FALSE)       AS latest_message_at,
    COUNT(a.id)                                                     AS attachment_count
FROM channels c
LEFT JOIN servers s      ON s.id = c.server_id
LEFT JOIN messages m     ON m.channel_id = c.id
LEFT JOIN attachments a  ON a.message_id = m.id AND m.is_deleted = FALSE
GROUP BY c.id, c.server_id, s.name, c.name, c.channel_type, c.region_code;

-- -----------------------------------------------------------------------------
-- View 2: v_user_unread_counts
-- Computes exact unread message counts per user across all accessible channels
-- (both server memberships and direct messages), excluding the user's own
-- messages and soft-deleted messages.
-- -----------------------------------------------------------------------------
CREATE OR REPLACE VIEW v_user_unread_counts AS
WITH accessible_channels AS (
    -- Server channels accessible via membership
    SELECT
        mb.user_id,
        c.id AS channel_id,
        c.server_id,
        c.name AS channel_name,
        c.channel_type
    FROM memberships mb
    JOIN channels c ON c.server_id = mb.server_id

    UNION ALL

    -- Direct message channels where user is participant A or B
    SELECT
        u.id AS user_id,
        c.id AS channel_id,
        NULL::UUID AS server_id,
        c.name AS channel_name,
        c.channel_type
    FROM channels c
    JOIN users u ON (u.id = c.dm_user_a_id OR u.id = c.dm_user_b_id)
    WHERE c.channel_type = 'dm'
)
-- Counts stop at 100 (the UI shows "99+"), so a channel nobody has opened costs at most
-- 100 index entries instead of its whole history.
SELECT
    ac.user_id,
    ac.channel_id,
    ac.server_id,
    ac.channel_name,
    ac.channel_type,
    rr.last_read_message_id,
    rr.last_read_at,
    n.unread_count
FROM accessible_channels ac
LEFT JOIN read_receipts rr
       ON rr.channel_id = ac.channel_id
      AND rr.user_id    = ac.user_id
CROSS JOIN LATERAL (
    SELECT COUNT(*) AS unread_count
    FROM (
        SELECT 1
        FROM messages m
        WHERE m.channel_id = ac.channel_id
          AND m.is_deleted = FALSE
          AND m.sender_id <> ac.user_id
          AND (rr.last_read_at IS NULL OR m.created_at > rr.last_read_at)
        LIMIT 100
    ) capped
) n;
