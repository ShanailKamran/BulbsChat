-- =============================================================================
-- BulbsChat – Phase 1 Deterministic Sample Seed Data
-- Uses fixed UUIDs so views, queries, and tests produce reproducible results.
-- =============================================================================

-- Users (Taha Aleem, Shanail Kamran, plus 3 sample users across KHI, LHE, ISB)
INSERT INTO users (
    id, user_name, normalized_user_name, email, normalized_email,
    email_confirmed, password_hash, display_name, status_text, home_region, is_active
) VALUES
    ('10000000-0000-0000-0000-000000000001', 'taha.aleem',     'TAHA.ALEEM',     'taha@bulbschat.local',    'TAHA@BULBSCHAT.LOCAL',    TRUE, 'AQAAAAIAAYagAAAAEDummyHashTaha0001',    'Taha Aleem',     'Building Citus cluster', 'KHI', TRUE),
    ('10000000-0000-0000-0000-000000000002', 'shanail.kamran', 'SHANAIL.KAMRAN', 'shanail@bulbschat.local', 'SHANAIL@BULBSCHAT.LOCAL', TRUE, 'AQAAAAIAAYagAAAAEDummyHashShanail0002', 'Shanail Kamran', 'Designing BCNF schema',  'LHE', TRUE),
    ('10000000-0000-0000-0000-000000000003', 'ayesha.khan',    'AYESHA.KHAN',    'ayesha@bulbschat.local',  'AYESHA@BULBSCHAT.LOCAL',  TRUE, 'AQAAAAIAAYagAAAAEDummyHashAyesha0003',  'Ayesha Khan',    'Online from Islamabad',  'ISB', TRUE),
    ('10000000-0000-0000-0000-000000000004', 'bilal.ahmed',    'BILAL.AHMED',    'bilal@bulbschat.local',   'BILAL@BULBSCHAT.LOCAL',   TRUE, 'AQAAAAIAAYagAAAAEDummyHashBilal0004',   'Bilal Ahmed',    'Testing SignalR',        'KHI', TRUE),
    ('10000000-0000-0000-0000-000000000005', 'suspended.user', 'SUSPENDED.USER', 'banned@bulbschat.local',  'BANNED@BULBSCHAT.LOCAL',  FALSE,'AQAAAAIAAYagAAAAEDummyHashBanned0005',  'Suspended User', 'Inactive account',       'LHE', FALSE)
ON CONFLICT (id) DO NOTHING;

-- Servers
INSERT INTO servers (id, name, slug, description, owner_id, region_code, is_public, max_members) VALUES
    ('20000000-0000-0000-0000-000000000001', 'BulbsChat Engineering', 'bulbschat-eng',  'Core ADB project workspace',    '10000000-0000-0000-0000-000000000001', 'KHI', FALSE, 100),
    ('20000000-0000-0000-0000-000000000002', 'Pakistan DB Community', 'pk-db-community','Distributed databases study group','10000000-0000-0000-0000-000000000002', 'LHE', TRUE,  500)
ON CONFLICT (id) DO NOTHING;

-- Memberships
INSERT INTO memberships (id, server_id, user_id, role, nickname) VALUES
    ('30000000-0000-0000-0000-000000000001', '20000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000001', 'owner',     'Taha'),
    ('30000000-0000-0000-0000-000000000002', '20000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000002', 'admin',     'Shanail'),
    ('30000000-0000-0000-0000-000000000003', '20000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000003', 'member',    'Ayesha'),
    ('30000000-0000-0000-0000-000000000004', '20000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000002', 'owner',     'Shanail'),
    ('30000000-0000-0000-0000-000000000005', '20000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000001', 'moderator', 'Taha'),
    ('30000000-0000-0000-0000-000000000006', '20000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000004', 'member',    'Bilal')
ON CONFLICT (id) DO NOTHING;

-- Channels (4 server channels + 1 DM between Taha and Shanail)
INSERT INTO channels (id, server_id, name, topic, channel_type, region_code, is_private, dm_user_a_id, dm_user_b_id, created_by) VALUES
    ('40000000-0000-0000-0000-000000000001', '20000000-0000-0000-0000-000000000001', 'general',       'Team coordination and standups',       'text',         'KHI', FALSE, NULL, NULL, '10000000-0000-0000-0000-000000000001'),
    ('40000000-0000-0000-0000-000000000002', '20000000-0000-0000-0000-000000000001', 'announcements', 'Release milestones and viva dates',    'announcement', 'KHI', FALSE, NULL, NULL, '10000000-0000-0000-0000-000000000001'),
    ('40000000-0000-0000-0000-000000000003', '20000000-0000-0000-0000-000000000001', 'db-design',     'BCNF schema, Citus sharding & plans',  'text',         'ISB', TRUE,  NULL, NULL, '10000000-0000-0000-0000-000000000002'),
    ('40000000-0000-0000-0000-000000000004', '20000000-0000-0000-0000-000000000002', 'postgres-tips', 'Indexing, MVCC, and EXPLAIN ANALYZE',  'text',         'LHE', FALSE, NULL, NULL, '10000000-0000-0000-0000-000000000002'),
    ('40000000-0000-0000-0000-000000000005', NULL,                                   'dm-taha-shanail','Direct message: Taha & Shanail',      'dm',           'KHI', TRUE,  '10000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000001')
ON CONFLICT (id) DO NOTHING;

-- Sample Messages across days for analytical/rolling queries
INSERT INTO messages (id, channel_id, sender_id, client_message_id, region_code, content, client_sent_at, created_at) VALUES
    ('50000000-0000-0000-0000-000000000001', '40000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000001', '60000000-0000-0000-0000-000000000001', 'KHI', 'Welcome to BulbsChat! Phase 1 PostgreSQL schema is live.', NOW() - INTERVAL '3 days', NOW() - INTERVAL '3 days'),
    ('50000000-0000-0000-0000-000000000002', '40000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000002', '60000000-0000-0000-0000-000000000002', 'KHI', 'I finished the workload table, CAP/BASE matrix, and ER diagram.', NOW() - INTERVAL '2 days', NOW() - INTERVAL '2 days'),
    ('50000000-0000-0000-0000-000000000003', '40000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000003', '60000000-0000-0000-0000-000000000003', 'KHI', 'PostgreSQL full-text search with GIN indexes looks fast.', NOW() - INTERVAL '1 day',  NOW() - INTERVAL '1 day'),
    ('50000000-0000-0000-0000-000000000004', '40000000-0000-0000-0000-000000000003', '10000000-0000-0000-0000-000000000002', '60000000-0000-0000-0000-000000000004', 'ISB', 'Verified BCNF normalization on all eight relational tables.', NOW() - INTERVAL '12 hours', NOW() - INTERVAL '12 hours'),
    ('50000000-0000-0000-0000-000000000005', '40000000-0000-0000-0000-000000000004', '10000000-0000-0000-0000-000000000004', '60000000-0000-0000-0000-000000000005', 'LHE', 'Tip: use EXPLAIN (ANALYZE, BUFFERS) to compare B-Tree vs Hash indexes.', NOW() - INTERVAL '6 hours', NOW() - INTERVAL '6 hours'),
    ('50000000-0000-0000-0000-000000000006', '40000000-0000-0000-0000-000000000005', '10000000-0000-0000-0000-000000000001', '60000000-0000-0000-0000-000000000006', 'KHI', 'Hey Shanail, push your Phase 1 branch to my GitHub repo whenever ready!', NOW() - INTERVAL '2 hours', NOW() - INTERVAL '2 hours')
ON CONFLICT (id) DO NOTHING;

-- Update channels.last_message_at to match seed messages
UPDATE channels c
   SET last_message_at = sub.max_sent
  FROM (
      SELECT channel_id, MAX(client_sent_at) AS max_sent
        FROM messages
       GROUP BY channel_id
  ) sub
 WHERE c.id = sub.channel_id;

-- Read Receipts
INSERT INTO read_receipts (id, channel_id, user_id, last_read_message_id, region_code, last_read_at) VALUES
    ('70000000-0000-0000-0000-000000000001', '40000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000001', '50000000-0000-0000-0000-000000000002', 'KHI', NOW() - INTERVAL '2 days' + INTERVAL '5 minutes'),
    ('70000000-0000-0000-0000-000000000002', '40000000-0000-0000-0000-000000000001', '10000000-0000-0000-0000-000000000002', '50000000-0000-0000-0000-000000000003', 'KHI', NOW() - INTERVAL '1 hour')
ON CONFLICT (id) DO NOTHING;

-- Attachments
INSERT INTO attachments (id, message_id, uploaded_by, file_name, content_type, file_size_bytes, storage_url, checksum_sha256) VALUES
    ('80000000-0000-0000-0000-000000000001', '50000000-0000-0000-0000-000000000002', '10000000-0000-0000-0000-000000000002', 'er-diagram.png', 'image/png', 245760, 'https://storage.bulbschat.local/er-diagram.png', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'),
    ('80000000-0000-0000-0000-000000000002', '50000000-0000-0000-0000-000000000004', '10000000-0000-0000-0000-000000000002', 'bcnf-proof.pdf', 'application/pdf', 1048576, 'https://storage.bulbschat.local/bcnf-proof.pdf', 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb')
ON CONFLICT (id) DO NOTHING;
