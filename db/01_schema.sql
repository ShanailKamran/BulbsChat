-- =============================================================================
-- BulbsChat – Phase 1 Relational Schema (3NF / BCNF)
-- Target Engine: PostgreSQL 17
-- Team: Taha Aleem (03-134232-103), Shanail Kamran (03-134232-079)
-- =============================================================================

CREATE EXTENSION IF NOT EXISTS pgcrypto;

-- -----------------------------------------------------------------------------
-- 1. USERS (Identity-compatible, ready for Phase 4 vertical fragmentation)
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS users (
    id                      UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    user_name               VARCHAR(50)  NOT NULL UNIQUE,
    normalized_user_name    VARCHAR(50)  NOT NULL UNIQUE,
    email                   VARCHAR(255) NOT NULL UNIQUE,
    normalized_email        VARCHAR(255) NOT NULL UNIQUE,
    email_confirmed         BOOLEAN      NOT NULL DEFAULT FALSE,
    password_hash           TEXT         NOT NULL,
    security_stamp          TEXT         NOT NULL DEFAULT gen_random_uuid()::text,
    concurrency_stamp       TEXT         NOT NULL DEFAULT gen_random_uuid()::text,
    phone_number            VARCHAR(30),
    phone_number_confirmed  BOOLEAN      NOT NULL DEFAULT FALSE,
    two_factor_enabled      BOOLEAN      NOT NULL DEFAULT FALSE,
    lockout_end             TIMESTAMPTZ,
    lockout_enabled         BOOLEAN      NOT NULL DEFAULT TRUE,
    access_failed_count     INTEGER      NOT NULL DEFAULT 0,
    display_name            VARCHAR(100) NOT NULL,
    avatar_url              TEXT,
    status_text             VARCHAR(160),
    home_region             VARCHAR(20)  NOT NULL DEFAULT 'KHI',
    is_active               BOOLEAN      NOT NULL DEFAULT TRUE,
    created_at              TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_at              TIMESTAMPTZ  NOT NULL DEFAULT NOW(),

    CONSTRAINT chk_users_username_len     CHECK (length(trim(user_name)) >= 3),
    CONSTRAINT chk_users_email_format     CHECK (position('@' IN email) > 1),
    CONSTRAINT chk_users_display_name     CHECK (length(trim(display_name)) > 0),
    CONSTRAINT chk_users_home_region      CHECK (home_region IN ('KHI', 'LHE', 'ISB')),
    CONSTRAINT chk_users_failed_count     CHECK (access_failed_count >= 0)
);

-- -----------------------------------------------------------------------------
-- 2. SERVERS (Chat workspaces / guilds)
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS servers (
    id              UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    name            VARCHAR(100) NOT NULL,
    slug            VARCHAR(100) NOT NULL UNIQUE,
    description     TEXT,
    owner_id        UUID         NOT NULL REFERENCES users(id) ON DELETE RESTRICT,
    region_code     VARCHAR(20)  NOT NULL DEFAULT 'KHI',
    is_public       BOOLEAN      NOT NULL DEFAULT FALSE,
    max_members     INTEGER      NOT NULL DEFAULT 500,
    created_at      TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    updated_at      TIMESTAMPTZ  NOT NULL DEFAULT NOW(),

    CONSTRAINT chk_servers_name           CHECK (length(trim(name)) >= 2),
    CONSTRAINT chk_servers_slug_format    CHECK (slug ~ '^[a-z0-9]+(-[a-z0-9]+)*$'),
    CONSTRAINT chk_servers_region         CHECK (region_code IN ('KHI', 'LHE', 'ISB')),
    CONSTRAINT chk_servers_max_members    CHECK (max_members BETWEEN 2 AND 100000)
);

-- -----------------------------------------------------------------------------
-- 3. CHANNELS (Server text/announcement channels and 1-to-1 DMs)
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS channels (
    id              UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    server_id       UUID         REFERENCES servers(id) ON DELETE CASCADE,
    name            VARCHAR(100) NOT NULL,
    topic           VARCHAR(300),
    channel_type    VARCHAR(20)  NOT NULL DEFAULT 'text',
    region_code     VARCHAR(20)  NOT NULL DEFAULT 'KHI',
    is_private      BOOLEAN      NOT NULL DEFAULT FALSE,
    dm_user_a_id    UUID         REFERENCES users(id) ON DELETE RESTRICT,
    dm_user_b_id    UUID         REFERENCES users(id) ON DELETE RESTRICT,
    created_by      UUID         NOT NULL REFERENCES users(id) ON DELETE RESTRICT,
    created_at      TIMESTAMPTZ  NOT NULL DEFAULT NOW(),
    last_message_at TIMESTAMPTZ,

    CONSTRAINT chk_channels_name          CHECK (length(trim(name)) >= 1),
    CONSTRAINT chk_channels_type          CHECK (channel_type IN ('text', 'announcement', 'dm')),
    CONSTRAINT chk_channels_region        CHECK (region_code IN ('KHI', 'LHE', 'ISB')),
    CONSTRAINT chk_channels_scope         CHECK (
        (channel_type = 'dm' AND server_id IS NULL AND dm_user_a_id IS NOT NULL AND dm_user_b_id IS NOT NULL AND dm_user_a_id < dm_user_b_id)
        OR
        (channel_type <> 'dm' AND server_id IS NOT NULL AND dm_user_a_id IS NULL AND dm_user_b_id IS NULL)
    )
);

CREATE UNIQUE INDEX IF NOT EXISTS uq_channels_server_lower_name
    ON channels (server_id, lower(name))
    WHERE server_id IS NOT NULL;

CREATE UNIQUE INDEX IF NOT EXISTS uq_channels_dm_pair
    ON channels (dm_user_a_id, dm_user_b_id)
    WHERE channel_type = 'dm';

-- -----------------------------------------------------------------------------
-- 4. MEMBERSHIPS (M:N join table between Users and Servers)
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS memberships (
    id              UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    server_id       UUID        NOT NULL REFERENCES servers(id) ON DELETE CASCADE,
    user_id         UUID        NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    role            VARCHAR(20) NOT NULL DEFAULT 'member',
    nickname        VARCHAR(80),
    is_muted        BOOLEAN     NOT NULL DEFAULT FALSE,
    joined_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    CONSTRAINT uq_memberships_server_user UNIQUE (server_id, user_id),
    CONSTRAINT chk_memberships_role       CHECK (role IN ('owner', 'admin', 'moderator', 'member'))
);

-- -----------------------------------------------------------------------------
-- 5. MESSAGES (Idempotent, full-text searchable, region-tagged for Citus)
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS messages (
    id                   UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    channel_id           UUID        NOT NULL REFERENCES channels(id) ON DELETE CASCADE,
    sender_id            UUID        NOT NULL REFERENCES users(id) ON DELETE RESTRICT,
    client_message_id    UUID        NOT NULL,
    region_code          VARCHAR(20) NOT NULL DEFAULT 'KHI',
    content              TEXT        NOT NULL,
    reply_to_message_id  UUID        REFERENCES messages(id) ON DELETE SET NULL,
    client_sent_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    created_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    edited_at            TIMESTAMPTZ,
    is_deleted           BOOLEAN     NOT NULL DEFAULT FALSE,
    deleted_at           TIMESTAMPTZ,
    search_vector        TSVECTOR    GENERATED ALWAYS AS (to_tsvector('english', coalesce(content, ''))) STORED,

    CONSTRAINT uq_messages_idempotency    UNIQUE (channel_id, sender_id, client_message_id),
    CONSTRAINT chk_messages_region        CHECK (region_code IN ('KHI', 'LHE', 'ISB')),
    CONSTRAINT chk_messages_content       CHECK (length(trim(content)) > 0 AND length(content) <= 4000),
    CONSTRAINT chk_messages_delete_state  CHECK (
        (is_deleted = FALSE AND deleted_at IS NULL)
        OR
        (is_deleted = TRUE AND deleted_at IS NOT NULL)
    ),
    CONSTRAINT chk_messages_no_self_reply CHECK (reply_to_message_id IS NULL OR reply_to_message_id <> id)
);

CREATE INDEX IF NOT EXISTS idx_messages_channel_timeline
    ON messages (channel_id, client_sent_at DESC, id DESC)
    WHERE is_deleted = FALSE;

-- Unread counting: messages in a channel newer than a read pointer.
CREATE INDEX IF NOT EXISTS idx_messages_channel_created
    ON messages (channel_id, created_at)
    WHERE is_deleted = FALSE;

CREATE INDEX IF NOT EXISTS idx_messages_search_gin
    ON messages USING GIN (search_vector);

-- -----------------------------------------------------------------------------
-- 6. READ RECEIPTS (Monotonic per-user read pointer per channel)
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS read_receipts (
    id                    UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    channel_id            UUID        NOT NULL REFERENCES channels(id) ON DELETE CASCADE,
    user_id               UUID        NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    last_read_message_id  UUID        REFERENCES messages(id) ON DELETE SET NULL,
    region_code           VARCHAR(20) NOT NULL DEFAULT 'KHI',
    last_read_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    CONSTRAINT uq_read_receipts_channel_user UNIQUE (channel_id, user_id),
    CONSTRAINT chk_read_receipts_region      CHECK (region_code IN ('KHI', 'LHE', 'ISB'))
);

-- -----------------------------------------------------------------------------
-- 7. ATTACHMENTS (File metadata tied to messages)
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS attachments (
    id               UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    message_id       UUID         NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
    uploaded_by      UUID         NOT NULL REFERENCES users(id) ON DELETE RESTRICT,
    file_name        VARCHAR(255) NOT NULL,
    content_type     VARCHAR(120) NOT NULL,
    file_size_bytes  BIGINT       NOT NULL,
    storage_url      TEXT         NOT NULL,
    checksum_sha256  CHAR(64)     NOT NULL,
    created_at       TIMESTAMPTZ  NOT NULL DEFAULT NOW(),

    CONSTRAINT chk_attachments_filename   CHECK (length(trim(file_name)) > 0),
    CONSTRAINT chk_attachments_size       CHECK (file_size_bytes > 0 AND file_size_bytes <= 52428800),
    CONSTRAINT chk_attachments_checksum   CHECK (checksum_sha256 ~ '^[0-9a-fA-F]{64}$')
);

CREATE INDEX IF NOT EXISTS idx_attachments_message_id
    ON attachments (message_id);

-- "Delete for me": hides a message from one user's view only.
CREATE TABLE IF NOT EXISTS message_hides (
    user_id     UUID        NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    message_id  UUID        NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
    hidden_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, message_id)
);

-- Global admins (ban users, delete servers, app settings, global emojis) and server icons.
ALTER TABLE users   ADD COLUMN IF NOT EXISTS is_global_admin BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE servers ADD COLUMN IF NOT EXISTS icon_url VARCHAR(300);

-- One row per (message, user, emoji). emoji is a unicode emoji or :custom_name:.
CREATE TABLE IF NOT EXISTS message_reactions (
    message_id  UUID        NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
    user_id     UUID        NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    emoji       VARCHAR(64) NOT NULL,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (message_id, user_id, emoji)
);

-- server_id NULL = global emoji (added by a global admin); otherwise added by that server's admins.
CREATE TABLE IF NOT EXISTS custom_emojis (
    id          UUID         PRIMARY KEY DEFAULT gen_random_uuid(),
    server_id   UUID         REFERENCES servers(id) ON DELETE CASCADE,
    name        VARCHAR(32)  NOT NULL CHECK (name ~ '^[a-z0-9_]{2,32}$'),
    url         VARCHAR(300) NOT NULL,
    created_by  UUID         REFERENCES users(id) ON DELETE SET NULL,
    created_at  TIMESTAMPTZ  NOT NULL DEFAULT NOW()
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_custom_emojis_scope_name
    ON custom_emojis (COALESCE(server_id, '00000000-0000-0000-0000-000000000000'::uuid), name);

-- "Close chat": hides a DM from one user's sidebar until a newer message arrives.
CREATE TABLE IF NOT EXISTS channel_closes (
    user_id     UUID        NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    channel_id  UUID        NOT NULL REFERENCES channels(id) ON DELETE CASCADE,
    closed_at   TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, channel_id)
);

-- End-to-end encrypted DMs: the browser's ECDH P-256 public key (base64 raw) and its private key
-- wrapped with AES-GCM under a key derived from the user's password in the browser. The server never sees either secret.
ALTER TABLE users ADD COLUMN IF NOT EXISTS e2e_public_key  VARCHAR(200);
ALTER TABLE users ADD COLUMN IF NOT EXISTS e2e_wrapped_key VARCHAR(1000);

CREATE TABLE IF NOT EXISTS app_settings (
    key    VARCHAR(64) PRIMARY KEY,
    value  TEXT        NOT NULL
);
INSERT INTO app_settings (key, value) VALUES ('max_upload_mb', '2') ON CONFLICT DO NOTHING;

-- BulbsBot answers "/chat ..." messages. password_hash '!' matches no password, so nobody can sign in as it.
-- Keep the id in sync with ChatBotService.BotUserId; banning it in the admin panel turns /chat off.
INSERT INTO users (id, user_name, normalized_user_name, email, normalized_email, password_hash, display_name)
VALUES ('00000000-0000-0000-0000-0000000000b0', 'bulbsbot', 'BULBSBOT', 'bulbsbot@bulbschat.invalid', 'BULBSBOT@BULBSCHAT.INVALID', '!', 'BulbsBot')
ON CONFLICT DO NOTHING;

-- -----------------------------------------------------------------------------
-- 8. AUDIT LOG (Append-only forensic log populated by triggers & procedures)
-- -----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS audit_log (
    id           BIGSERIAL   PRIMARY KEY,
    entity_name  VARCHAR(60) NOT NULL,
    entity_id    UUID        NOT NULL,
    action       VARCHAR(20) NOT NULL,
    actor_id     UUID        REFERENCES users(id) ON DELETE SET NULL,
    old_data     JSONB,
    new_data     JSONB,
    occurred_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),

    CONSTRAINT chk_audit_action CHECK (action IN ('INSERT', 'UPDATE', 'SOFT_DELETE', 'DELETE'))
);

CREATE INDEX IF NOT EXISTS idx_audit_log_entity
    ON audit_log (entity_name, entity_id, occurred_at DESC);
