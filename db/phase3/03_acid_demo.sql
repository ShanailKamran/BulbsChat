-- =============================================================================
-- BulbsChat – Phase 3: ACID Demonstration (COMMIT, ROLLBACK, SAVEPOINT)
-- =============================================================================

\pset pager off
\set ON_ERROR_STOP on

\echo '=== 1. ATOMICITY & ROLLBACK DEMO ==='
BEGIN;
    INSERT INTO servers (id, name, slug, owner_id, region_code, is_public)
    VALUES ('99999999-0000-0000-0000-000000000001', 'Rollback Test Server', 'rollback-test-srv',
            '10000000-0000-0000-0000-000000000002', 'LHE', TRUE);
    SELECT name, slug FROM servers WHERE id = '99999999-0000-0000-0000-000000000001';
ROLLBACK;

\echo '--- After ROLLBACK (must return 0 rows) ---'
SELECT COUNT(*) AS remaining_after_rollback
FROM servers WHERE id = '99999999-0000-0000-0000-000000000001';

\echo '=== 2. SAVEPOINT & PARTIAL ROLLBACK + COMMIT DEMO ==='
BEGIN;
    INSERT INTO servers (id, name, slug, owner_id, region_code, is_public)
    VALUES ('99999999-0000-0000-0000-000000000002', 'Savepoint Server', 'savepoint-srv',
            '10000000-0000-0000-0000-000000000002', 'LHE', TRUE);

    INSERT INTO memberships (server_id, user_id, role)
    VALUES ('99999999-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000002', 'owner');

    SAVEPOINT sp_before_bad_channel;

    -- Insert a valid channel, then simulate an application abort before rolling back to savepoint
    INSERT INTO channels (id, server_id, name, channel_type, region_code, created_by)
    VALUES ('99999999-0000-0000-0000-000000000003', '99999999-0000-0000-0000-000000000002',
            'aborted-channel', 'text', 'LHE', '10000000-0000-0000-0000-000000000002');

    ROLLBACK TO SAVEPOINT sp_before_bad_channel;

    -- Insert the final approved channel and commit
    INSERT INTO channels (id, server_id, name, channel_type, region_code, created_by)
    VALUES ('99999999-0000-0000-0000-000000000004', '99999999-0000-0000-0000-000000000002',
            'committed-channel', 'text', 'LHE', '10000000-0000-0000-0000-000000000002');
COMMIT;

\echo '--- After COMMIT: server and committed-channel persist, aborted-channel rolled back ---'
SELECT s.slug, c.name AS channel_name
FROM servers s
JOIN channels c ON c.server_id = s.id
WHERE s.id = '99999999-0000-0000-0000-000000000002';

-- Clean up demo server so database stays clean for repeated runs
DELETE FROM servers WHERE id = '99999999-0000-0000-0000-000000000002';
