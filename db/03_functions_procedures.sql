-- =============================================================================
-- BulbsChat – Phase 1 Function (1) & Stored Procedures (2)
-- =============================================================================

-- -----------------------------------------------------------------------------
-- Function 1: fn_get_channel_unread_count(p_user_id, p_channel_id)
-- Validates channel existence and user authorization before returning the exact
-- unread count for a single (user, channel) pair.
-- -----------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION fn_get_channel_unread_count(
    p_user_id    UUID,
    p_channel_id UUID
)
RETURNS BIGINT
LANGUAGE plpgsql
STABLE
AS $$
DECLARE
    v_channel       RECORD;
    v_has_access    BOOLEAN := FALSE;
    v_last_read_at  TIMESTAMPTZ;
    v_unread        BIGINT := 0;
BEGIN
    SELECT id, server_id, channel_type, dm_user_a_id, dm_user_b_id
      INTO v_channel
      FROM channels
     WHERE id = p_channel_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Channel % does not exist', p_channel_id
            USING ERRCODE = 'P0002';
    END IF;

    IF v_channel.channel_type = 'dm' THEN
        v_has_access := (p_user_id = v_channel.dm_user_a_id OR p_user_id = v_channel.dm_user_b_id);
    ELSE
        SELECT EXISTS (
            SELECT 1
              FROM memberships
             WHERE server_id = v_channel.server_id
               AND user_id   = p_user_id
        ) INTO v_has_access;
    END IF;

    IF NOT v_has_access THEN
        RAISE EXCEPTION 'User % does not have access to channel %', p_user_id, p_channel_id
            USING ERRCODE = '42501';
    END IF;

    SELECT last_read_at
      INTO v_last_read_at
      FROM read_receipts
     WHERE channel_id = p_channel_id
       AND user_id    = p_user_id;

    SELECT COUNT(*)
      INTO v_unread
      FROM messages
     WHERE channel_id = p_channel_id
       AND is_deleted = FALSE
       AND sender_id <> p_user_id
       AND (v_last_read_at IS NULL OR created_at > v_last_read_at);

    RETURN v_unread;
END;
$$;

-- -----------------------------------------------------------------------------
-- Stored Procedure 1: sp_create_server_with_owner
-- Atomically creates a server, registers the owner in memberships as 'owner',
-- creates the default #general channel, and writes an audit_log record.
-- -----------------------------------------------------------------------------
CREATE OR REPLACE PROCEDURE sp_create_server_with_owner(
    IN  p_owner_id           UUID,
    IN  p_name               VARCHAR(100),
    IN  p_slug               VARCHAR(100),
    IN  p_description        TEXT,
    IN  p_region_code        VARCHAR(20),
    IN  p_is_public          BOOLEAN,
    IN  p_max_members        INTEGER,
    OUT p_server_id          UUID,
    OUT p_default_channel_id UUID
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_owner_active BOOLEAN;
BEGIN
    SELECT is_active
      INTO v_owner_active
      FROM users
     WHERE id = p_owner_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Owner user % does not exist', p_owner_id
            USING ERRCODE = 'P0002';
    END IF;

    IF v_owner_active IS DISTINCT FROM TRUE THEN
        RAISE EXCEPTION 'Inactive user % cannot create a server', p_owner_id
            USING ERRCODE = '42501';
    END IF;

    INSERT INTO servers (name, slug, description, owner_id, region_code, is_public, max_members)
    VALUES (p_name, lower(trim(p_slug)), p_description, p_owner_id, p_region_code, p_is_public, p_max_members)
    RETURNING id INTO p_server_id;

    INSERT INTO memberships (server_id, user_id, role)
    VALUES (p_server_id, p_owner_id, 'owner');

    INSERT INTO channels (server_id, name, topic, channel_type, region_code, is_private, created_by)
    VALUES (p_server_id, 'general', 'Default general discussion channel', 'text', p_region_code, FALSE, p_owner_id)
    RETURNING id INTO p_default_channel_id;

    INSERT INTO audit_log (entity_name, entity_id, action, actor_id, new_data)
    VALUES (
        'servers',
        p_server_id,
        'INSERT',
        p_owner_id,
        jsonb_build_object(
            'name', p_name,
            'slug', lower(trim(p_slug)),
            'region_code', p_region_code,
            'default_channel_id', p_default_channel_id
        )
    );
END;
$$;

-- -----------------------------------------------------------------------------
-- Stored Procedure 2: sp_send_message_idempotent
-- Inserts a message idempotently using (channel_id, sender_id, client_message_id).
-- Duplicate retries return the original message id with p_was_duplicate = TRUE
-- without inserting a second row. Updates channels.last_message_at on new sends.
-- -----------------------------------------------------------------------------
CREATE OR REPLACE PROCEDURE sp_send_message_idempotent(
    IN  p_channel_id         UUID,
    IN  p_sender_id          UUID,
    IN  p_client_message_id  UUID,
    IN  p_content            TEXT,
    IN  p_reply_to_message_id UUID,
    IN  p_client_sent_at     TIMESTAMPTZ,
    OUT p_message_id         UUID,
    OUT p_was_duplicate      BOOLEAN
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_channel_region VARCHAR(20);
    v_effective_sent TIMESTAMPTZ := COALESCE(p_client_sent_at, NOW());
BEGIN
    SELECT region_code
      INTO v_channel_region
      FROM channels
     WHERE id = p_channel_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Channel % does not exist', p_channel_id
            USING ERRCODE = 'P0002';
    END IF;

    INSERT INTO messages (
        channel_id,
        sender_id,
        client_message_id,
        region_code,
        content,
        reply_to_message_id,
        client_sent_at
    )
    VALUES (
        p_channel_id,
        p_sender_id,
        p_client_message_id,
        v_channel_region,
        p_content,
        p_reply_to_message_id,
        v_effective_sent
    )
    ON CONFLICT (channel_id, sender_id, client_message_id) DO NOTHING
    RETURNING id INTO p_message_id;

    IF p_message_id IS NULL THEN
        SELECT id
          INTO p_message_id
          FROM messages
         WHERE channel_id        = p_channel_id
           AND sender_id         = p_sender_id
           AND client_message_id = p_client_message_id;

        p_was_duplicate := TRUE;
    ELSE
        p_was_duplicate := FALSE;

        UPDATE channels
           SET last_message_at = GREATEST(COALESCE(last_message_at, v_effective_sent), v_effective_sent)
         WHERE id = p_channel_id;
    END IF;
END;
$$;
