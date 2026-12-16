-- =============================================================================
-- BulbsChat – Phase 1 Triggers (2 Triggers)
-- =============================================================================

-- -----------------------------------------------------------------------------
-- Trigger 1: trg_messages_check_sender_membership (BEFORE INSERT ON messages)
-- Enforces domain authorization and integrity at the database layer:
--   1. Sender must be an active user.
--   2. Sender must be a member of the channel's server (or a DM participant).
--   3. If reply_to_message_id is supplied, the parent message must belong to
--      the same channel.
-- -----------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION fn_messages_check_sender_membership()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
    v_sender_active BOOLEAN;
    v_channel       RECORD;
    v_is_member     BOOLEAN := FALSE;
    v_reply_channel UUID;
BEGIN
    SELECT is_active
      INTO v_sender_active
      FROM users
     WHERE id = NEW.sender_id;

    IF NOT FOUND OR v_sender_active IS DISTINCT FROM TRUE THEN
        RAISE EXCEPTION 'Sender % is missing or inactive', NEW.sender_id
            USING ERRCODE = '42501';
    END IF;

    -- BulbsBot replies wherever /chat was used (servers and DMs); the app checks the asker's access.
    IF NEW.sender_id = '00000000-0000-0000-0000-0000000000b0'::uuid THEN
        RETURN NEW;
    END IF;

    SELECT id, server_id, channel_type, dm_user_a_id, dm_user_b_id
      INTO v_channel
      FROM channels
     WHERE id = NEW.channel_id;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Channel % does not exist', NEW.channel_id
            USING ERRCODE = 'P0002';
    END IF;

    IF v_channel.channel_type = 'dm' THEN
        v_is_member := (NEW.sender_id = v_channel.dm_user_a_id OR NEW.sender_id = v_channel.dm_user_b_id);
    ELSE
        SELECT EXISTS (
            SELECT 1
              FROM memberships
             WHERE server_id = v_channel.server_id
               AND user_id   = NEW.sender_id
        ) INTO v_is_member;
    END IF;

    IF NOT v_is_member THEN
        RAISE EXCEPTION 'User % is not authorized to post in channel %', NEW.sender_id, NEW.channel_id
            USING ERRCODE = '42501';
    END IF;

    IF NEW.reply_to_message_id IS NOT NULL THEN
        SELECT channel_id
          INTO v_reply_channel
          FROM messages
         WHERE id = NEW.reply_to_message_id;

        IF NOT FOUND OR v_reply_channel <> NEW.channel_id THEN
            RAISE EXCEPTION 'Reply target % does not belong to channel %', NEW.reply_to_message_id, NEW.channel_id
                USING ERRCODE = '23514';
        END IF;
    END IF;

    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_messages_check_sender_membership ON messages;
CREATE TRIGGER trg_messages_check_sender_membership
    BEFORE INSERT ON messages
    FOR EACH ROW
    EXECUTE FUNCTION fn_messages_check_sender_membership();

-- -----------------------------------------------------------------------------
-- Trigger 2: trg_messages_audit_changes (AFTER UPDATE OR DELETE ON messages)
-- Enforces immutability of soft-deleted messages and logs every message edit,
-- soft-delete, or hard delete into audit_log with old_data/new_data JSONB.
-- -----------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION fn_messages_audit_changes()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
DECLARE
    v_action VARCHAR(20);
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF OLD.is_deleted = TRUE THEN
            RAISE EXCEPTION 'Cannot modify already soft-deleted message %', OLD.id
                USING ERRCODE = 'P0001';
        END IF;

        IF OLD.is_deleted = FALSE AND NEW.is_deleted = TRUE THEN
            v_action := 'SOFT_DELETE';
        ELSE
            v_action := 'UPDATE';
        END IF;

        INSERT INTO audit_log (entity_name, entity_id, action, actor_id, old_data, new_data)
        VALUES (
            'messages',
            NEW.id,
            v_action,
            NEW.sender_id,
            jsonb_build_object(
                'content', OLD.content,
                'edited_at', OLD.edited_at,
                'is_deleted', OLD.is_deleted
            ),
            jsonb_build_object(
                'content', NEW.content,
                'edited_at', NEW.edited_at,
                'is_deleted', NEW.is_deleted,
                'deleted_at', NEW.deleted_at
            )
        );
        RETURN NEW;

    ELSIF TG_OP = 'DELETE' THEN
        INSERT INTO audit_log (entity_name, entity_id, action, actor_id, old_data, new_data)
        VALUES (
            'messages',
            OLD.id,
            'DELETE',
            OLD.sender_id,
            jsonb_build_object(
                'channel_id', OLD.channel_id,
                'content', OLD.content,
                'is_deleted', OLD.is_deleted
            ),
            NULL
        );
        RETURN OLD;
    END IF;

    RETURN NULL;
END;
$$;

DROP TRIGGER IF EXISTS trg_messages_audit_changes ON messages;
CREATE TRIGGER trg_messages_audit_changes
    AFTER UPDATE OR DELETE ON messages
    FOR EACH ROW
    EXECUTE FUNCTION fn_messages_audit_changes();
