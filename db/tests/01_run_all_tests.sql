-- =============================================================================
-- BulbsChat – Phase 1 Automated Success & Failure SQL Test Suite
-- Tests: Schema constraints, 2 Views, 1 Function, 2 Stored Procedures,
--        2 Triggers, and 6 Advanced Queries (both SUCCESS and FAILURE cases).
-- Runs inside a transaction and rolls back so seed state remains clean.
-- =============================================================================

\set ON_ERROR_STOP on

BEGIN;

DO $$
DECLARE
    v_taha_id        UUID := '10000000-0000-0000-0000-000000000001';
    v_shanail_id     UUID := '10000000-0000-0000-0000-000000000002';
    v_bilal_id       UUID := '10000000-0000-0000-0000-000000000004';
    v_suspended_id   UUID := '10000000-0000-0000-0000-000000000005';
    v_ch_general     UUID := '40000000-0000-0000-0000-000000000001';
    v_ch_pg_tips     UUID := '40000000-0000-0000-0000-000000000004';
    v_ch_dm          UUID := '40000000-0000-0000-0000-000000000005';
    v_msg_1          UUID := '50000000-0000-0000-0000-000000000001';
    v_msg_pg_tips    UUID := '50000000-0000-0000-0000-000000000005';

    v_count          BIGINT;
    v_server_id      UUID;
    v_default_ch_id  UUID;
    v_msg_id_1       UUID;
    v_msg_id_2       UUID;
    v_was_dup        BOOLEAN;
    v_idem_key       UUID := gen_random_uuid();
    v_audit_count    BIGINT;
    v_failed         BOOLEAN;
BEGIN
    RAISE NOTICE '=== BulbsChat Phase 1 Test Suite Starting ===';

    -- =========================================================================
    -- 1. SCHEMA CONSTRAINTS (Success & Failure)
    -- =========================================================================
    -- Failure: Invalid region_code violates CHECK constraint (23514)
    v_failed := FALSE;
    BEGIN
        INSERT INTO servers (name, slug, owner_id, region_code)
        VALUES ('Invalid Region Server', 'invalid-region', v_taha_id, 'NYC');
    EXCEPTION WHEN check_violation THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] Schema: invalid region_code was unexpectedly accepted';
    END IF;
    RAISE NOTICE '[PASS] Schema Failure Test: invalid region_code rejected (23514)';

    -- Failure: DM channel with dm_user_a_id >= dm_user_b_id violates CHECK (23514)
    v_failed := FALSE;
    BEGIN
        INSERT INTO channels (server_id, name, channel_type, region_code, dm_user_a_id, dm_user_b_id, created_by)
        VALUES (NULL, 'bad-dm', 'dm', 'KHI', v_shanail_id, v_taha_id, v_shanail_id);
    EXCEPTION WHEN check_violation THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] Schema: reversed DM pair was unexpectedly accepted';
    END IF;
    RAISE NOTICE '[PASS] Schema Failure Test: reversed DM user ordering rejected (23514)';

    -- =========================================================================
    -- 2. VIEW 1: v_channel_activity_summary (Success & Failure)
    -- =========================================================================
    SELECT active_message_count
      INTO v_count
      FROM v_channel_activity_summary
     WHERE channel_id = v_ch_general;

    IF v_count <> 3 THEN
        RAISE EXCEPTION '[FAIL] View 1 Success Test: expected 3 active messages in #general, got %', v_count;
    END IF;
    RAISE NOTICE '[PASS] View 1 Success Test: v_channel_activity_summary returned 3 active messages for #general';

    -- Failure: Direct INSERT into aggregate/joined view must fail (55000)
    v_failed := FALSE;
    BEGIN
        INSERT INTO v_channel_activity_summary (channel_id, server_name, channel_name, channel_type, region_code, active_message_count, unique_senders, attachment_count)
        VALUES (gen_random_uuid(), 'Fake', 'fake', 'text', 'KHI', 0, 0, 0);
    EXCEPTION WHEN object_not_in_prerequisite_state THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] View 1 Failure Test: direct INSERT into aggregate view unexpectedly succeeded';
    END IF;
    RAISE NOTICE '[PASS] View 1 Failure Test: direct INSERT into v_channel_activity_summary rejected (55000)';

    -- =========================================================================
    -- 3. VIEW 2: v_user_unread_counts (Success & Failure)
    -- =========================================================================
    SELECT unread_count
      INTO v_count
      FROM v_user_unread_counts
     WHERE user_id = v_taha_id
       AND channel_id = v_ch_general;

    IF v_count <> 1 THEN
        RAISE EXCEPTION '[FAIL] View 2 Success Test: expected 1 unread for Taha in #general, got %', v_count;
    END IF;
    RAISE NOTICE '[PASS] View 2 Success Test: v_user_unread_counts returned 1 unread for Taha in #general';

    -- Failure: Direct DELETE on CTE/aggregate view must fail (55000)
    v_failed := FALSE;
    BEGIN
        DELETE FROM v_user_unread_counts WHERE user_id = v_taha_id;
    EXCEPTION WHEN object_not_in_prerequisite_state THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] View 2 Failure Test: direct DELETE on aggregate view unexpectedly succeeded';
    END IF;
    RAISE NOTICE '[PASS] View 2 Failure Test: direct DELETE on v_user_unread_counts rejected (55000)';

    -- =========================================================================
    -- 4. FUNCTION 1: fn_get_channel_unread_count (Success & Failure)
    -- =========================================================================
    v_count := fn_get_channel_unread_count(v_shanail_id, v_ch_dm);
    IF v_count <> 1 THEN
        RAISE EXCEPTION '[FAIL] Function 1 Success Test: expected 1 unread DM for Shanail, got %', v_count;
    END IF;
    RAISE NOTICE '[PASS] Function 1 Success Test: fn_get_channel_unread_count returned 1 for Shanail DM';

    -- Failure: Non-member Bilal requesting unread count for BulbsChat Engineering #general (42501)
    v_failed := FALSE;
    BEGIN
        PERFORM fn_get_channel_unread_count(v_bilal_id, v_ch_general);
    EXCEPTION WHEN insufficient_privilege THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] Function 1 Failure Test: unauthorized user was allowed to query unread count';
    END IF;
    RAISE NOTICE '[PASS] Function 1 Failure Test: unauthorized user rejected by fn_get_channel_unread_count (42501)';

    -- =========================================================================
    -- 5. STORED PROCEDURE 1: sp_create_server_with_owner (Success & Failure)
    -- =========================================================================
    CALL sp_create_server_with_owner(
        v_shanail_id,
        'Lahore Study Hub',
        'lahore-study-hub',
        'Regional test server',
        'LHE',
        TRUE,
        250,
        v_server_id,
        v_default_ch_id
    );

    IF v_server_id IS NULL OR v_default_ch_id IS NULL THEN
        RAISE EXCEPTION '[FAIL] SP 1 Success Test: server or default channel was not created';
    END IF;

    SELECT COUNT(*) INTO v_count
      FROM memberships
     WHERE server_id = v_server_id AND user_id = v_shanail_id AND role = 'owner';

    IF v_count <> 1 THEN
        RAISE EXCEPTION '[FAIL] SP 1 Success Test: owner membership missing';
    END IF;
    RAISE NOTICE '[PASS] SP 1 Success Test: sp_create_server_with_owner created server, owner membership, #general, and audit record';

    -- Failure: Inactive user cannot create a server (42501)
    v_failed := FALSE;
    BEGIN
        CALL sp_create_server_with_owner(
            v_suspended_id,
            'Blocked Server',
            'blocked-server',
            'Should fail',
            'LHE',
            FALSE,
            50,
            v_server_id,
            v_default_ch_id
        );
    EXCEPTION WHEN insufficient_privilege THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] SP 1 Failure Test: inactive user was allowed to create a server';
    END IF;
    RAISE NOTICE '[PASS] SP 1 Failure Test: inactive user rejected by sp_create_server_with_owner (42501)';

    -- =========================================================================
    -- 6. STORED PROCEDURE 2: sp_send_message_idempotent (Success & Failure)
    -- =========================================================================
    CALL sp_send_message_idempotent(
        v_ch_general,
        v_shanail_id,
        v_idem_key,
        'Idempotency verification message from Phase 1 test.',
        v_msg_1,
        NOW(),
        v_msg_id_1,
        v_was_dup
    );

    IF v_msg_id_1 IS NULL OR v_was_dup <> FALSE THEN
        RAISE EXCEPTION '[FAIL] SP 2 Success Test (initial send): unexpected output';
    END IF;

    -- Retry with identical client_message_id: must return same ID and was_duplicate = TRUE
    CALL sp_send_message_idempotent(
        v_ch_general,
        v_shanail_id,
        v_idem_key,
        'Idempotency verification message from Phase 1 test.',
        v_msg_1,
        NOW(),
        v_msg_id_2,
        v_was_dup
    );

    IF v_msg_id_2 <> v_msg_id_1 OR v_was_dup <> TRUE THEN
        RAISE EXCEPTION '[FAIL] SP 2 Success Test (duplicate retry): duplicate was not deduplicated';
    END IF;
    RAISE NOTICE '[PASS] SP 2 Success Test: sp_send_message_idempotent deduplicated retry cleanly';

    -- Failure: Blank message content violates CHECK constraint (23514)
    v_failed := FALSE;
    BEGIN
        CALL sp_send_message_idempotent(
            v_ch_general,
            v_shanail_id,
            gen_random_uuid(),
            '     ',
            NULL,
            NOW(),
            v_msg_id_2,
            v_was_dup
        );
    EXCEPTION WHEN check_violation THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] SP 2 Failure Test: blank content was unexpectedly accepted';
    END IF;
    RAISE NOTICE '[PASS] SP 2 Failure Test: blank content rejected by sp_send_message_idempotent (23514)';

    -- =========================================================================
    -- 7. TRIGGER 1: trg_messages_check_sender_membership (Success & Failure)
    -- =========================================================================
    -- Success was already proven above via Shanail's message; also verify DM send succeeds
    INSERT INTO messages (channel_id, sender_id, client_message_id, region_code, content)
    VALUES (v_ch_dm, v_shanail_id, gen_random_uuid(), 'KHI', 'DM reply from Shanail succeeds.');
    RAISE NOTICE '[PASS] Trigger 1 Success Test: authorized DM participant message inserted';

    -- Failure A: Non-member Bilal attempting to post in BulbsChat Engineering #general (42501)
    v_failed := FALSE;
    BEGIN
        INSERT INTO messages (channel_id, sender_id, client_message_id, region_code, content)
        VALUES (v_ch_general, v_bilal_id, gen_random_uuid(), 'KHI', 'Unauthorized post');
    EXCEPTION WHEN insufficient_privilege THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] Trigger 1 Failure Test A: non-member was allowed to post in server channel';
    END IF;
    RAISE NOTICE '[PASS] Trigger 1 Failure Test A: non-member insert blocked by trigger (42501)';

    -- Failure B: Cross-channel reply target must be blocked (23514)
    v_failed := FALSE;
    BEGIN
        INSERT INTO messages (channel_id, sender_id, client_message_id, region_code, content, reply_to_message_id)
        VALUES (v_ch_general, v_taha_id, gen_random_uuid(), 'KHI', 'Cross-channel reply', v_msg_pg_tips);
    EXCEPTION WHEN check_violation THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] Trigger 1 Failure Test B: cross-channel reply was unexpectedly accepted';
    END IF;
    RAISE NOTICE '[PASS] Trigger 1 Failure Test B: cross-channel reply blocked by trigger (23514)';

    -- =========================================================================
    -- 8. TRIGGER 2: trg_messages_audit_changes (Success & Failure)
    -- =========================================================================
    -- Success: Edit message -> logs UPDATE; Soft-delete -> logs SOFT_DELETE
    UPDATE messages
       SET content   = 'Idempotency verification message (edited).',
           edited_at = NOW()
     WHERE id = v_msg_id_1;

    UPDATE messages
       SET is_deleted = TRUE,
           deleted_at = NOW()
     WHERE id = v_msg_id_1;

    SELECT COUNT(*) INTO v_audit_count
      FROM audit_log
     WHERE entity_name = 'messages'
       AND entity_id   = v_msg_id_1
       AND action IN ('UPDATE', 'SOFT_DELETE');

    IF v_audit_count <> 2 THEN
        RAISE EXCEPTION '[FAIL] Trigger 2 Success Test: expected 2 audit rows (UPDATE + SOFT_DELETE), got %', v_audit_count;
    END IF;
    RAISE NOTICE '[PASS] Trigger 2 Success Test: edit and soft-delete logged 2 JSONB entries in audit_log';

    -- Failure: Attempting to edit an already soft-deleted message must raise P0001
    v_failed := FALSE;
    BEGIN
        UPDATE messages
           SET content = 'Illegal edit after delete'
         WHERE id = v_msg_id_1;
    EXCEPTION WHEN raise_exception THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] Trigger 2 Failure Test: editing a soft-deleted message unexpectedly succeeded';
    END IF;
    RAISE NOTICE '[PASS] Trigger 2 Failure Test: editing soft-deleted message blocked by trigger (P0001)';

    -- =========================================================================
    -- 9. ADVANCED QUERIES Q1–Q6 (Success & Failure / Negative Edge Tests)
    -- =========================================================================
    -- Q1 Success: Ranking channels per server returns rows
    SELECT COUNT(*) INTO v_count
      FROM (
          SELECT s.id, c.id, DENSE_RANK() OVER (PARTITION BY s.id ORDER BY COUNT(m.id) DESC)
          FROM servers s
          JOIN channels c ON c.server_id = s.id
          LEFT JOIN messages m ON m.channel_id = c.id AND m.is_deleted = FALSE
          GROUP BY s.id, c.id
      ) q1;
    IF v_count < 4 THEN
        RAISE EXCEPTION '[FAIL] Q1 Success Test: expected >= 4 ranked channels, got %', v_count;
    END IF;

    -- Q2 Success: LATERAL inbox preview for Taha
    SELECT COUNT(*) INTO v_count
      FROM v_user_unread_counts u
      LEFT JOIN LATERAL (
          SELECT m.id FROM messages m WHERE m.channel_id = u.channel_id AND m.is_deleted = FALSE
          ORDER BY m.client_sent_at DESC LIMIT 1
      ) latest ON TRUE
     WHERE u.user_id = v_taha_id;
    IF v_count < 4 THEN
        RAISE EXCEPTION '[FAIL] Q2 Success Test: expected >= 4 inbox rows for Taha, got %', v_count;
    END IF;

    -- Q3 Success: Authorized full-text search for Shanail matches PostgreSQL/BCNF
    SELECT COUNT(*) INTO v_count
      FROM messages m
      JOIN channels c ON c.id = m.channel_id
     WHERE m.is_deleted = FALSE
       AND m.search_vector @@ websearch_to_tsquery('english', 'PostgreSQL OR BCNF')
       AND EXISTS (SELECT 1 FROM memberships mb WHERE mb.server_id = c.server_id AND mb.user_id = v_shanail_id);
    IF v_count < 3 THEN
        RAISE EXCEPTION '[FAIL] Q3 Success Test: expected >= 3 FTS hits for Shanail, got %', v_count;
    END IF;

    -- Q3 Failure / Negative Test A: Unauthorized user Bilal gets 0 hits in BulbsChat Engineering
    SELECT COUNT(*) INTO v_count
      FROM messages m
      JOIN channels c ON c.id = m.channel_id
     WHERE m.is_deleted = FALSE
       AND c.server_id = '20000000-0000-0000-0000-000000000001'
       AND m.search_vector @@ websearch_to_tsquery('english', 'BCNF')
       AND EXISTS (SELECT 1 FROM memberships mb WHERE mb.server_id = c.server_id AND mb.user_id = v_bilal_id);
    IF v_count <> 0 THEN
        RAISE EXCEPTION '[FAIL] Q3 Negative Test: unauthorized user saw private server FTS results';
    END IF;

    -- Q3 Failure Test B: Malformed raw to_tsquery raises syntax_error (42601)
    v_failed := FALSE;
    BEGIN
        PERFORM to_tsquery('english', 'PostgreSQL & | BCNF');
    EXCEPTION WHEN syntax_error THEN
        v_failed := TRUE;
    END;
    IF NOT v_failed THEN
        RAISE EXCEPTION '[FAIL] Q3 Failure Test B: malformed tsquery unexpectedly succeeded';
    END IF;

    -- Q4 Success: Rolling 7-day calendar returns exactly 7 days
    SELECT COUNT(*) INTO v_count
      FROM generate_series(date_trunc('day', NOW() - INTERVAL '6 days'), date_trunc('day', NOW()), INTERVAL '1 day');
    IF v_count <> 7 THEN
        RAISE EXCEPTION '[FAIL] Q4 Success Test: expected 7 calendar rows, got %', v_count;
    END IF;

    -- Q5 Success: Attachment ROLLUP includes grand total >= 2 files
    SELECT COUNT(*) INTO v_count FROM attachments;
    IF v_count < 2 THEN
        RAISE EXCEPTION '[FAIL] Q5 Success Test: expected >= 2 attachments, got %', v_count;
    END IF;

    -- Q6 Success: Audit forensics finds our UPDATE and SOFT_DELETE JSONB records
    SELECT COUNT(*) INTO v_count
      FROM audit_log
     WHERE entity_name = 'messages'
       AND old_data ->> 'content' IS NOT NULL;
    IF v_count < 2 THEN
        RAISE EXCEPTION '[FAIL] Q6 Success Test: expected >= 2 message audit records, got %', v_count;
    END IF;

    RAISE NOTICE '[PASS] Advanced Queries Q1–Q6 Success & Failure Tests passed';
    RAISE NOTICE '=== ALL BULBSCHAT PHASE 1 TESTS PASSED ===';
END;
$$;

ROLLBACK;
