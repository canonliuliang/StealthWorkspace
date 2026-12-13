-- Stealth Cloud Sync (Zero-Knowledge) D1 Schema

CREATE TABLE IF NOT EXISTS users (
    id TEXT PRIMARY KEY,
    email TEXT NOT NULL UNIQUE,
    kdf_salt TEXT NOT NULL,
    kdf_iterations INTEGER NOT NULL,
    server_salt TEXT NOT NULL,
    auth_verifier TEXT NOT NULL,
    revision INTEGER NOT NULL DEFAULT 0,
    failed_attempts INTEGER NOT NULL DEFAULT 0,
    locked_until INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS sessions (
    id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL,
    device_id TEXT NOT NULL,
    device_name TEXT NOT NULL,
    token_hash TEXT NOT NULL,
    expires_at INTEGER NOT NULL,
    created_at INTEGER NOT NULL,
    last_seen_at INTEGER NOT NULL DEFAULT 0,
    app_version TEXT NOT NULL DEFAULT '',
    FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_sessions_user ON sessions(user_id);

CREATE TABLE IF NOT EXISTS sync_objects (
    user_id TEXT NOT NULL,
    object_key TEXT NOT NULL,
    byte_length INTEGER NOT NULL,
    sha256 TEXT NOT NULL,
    chunk_count INTEGER NOT NULL DEFAULT 0,
    storage_kind TEXT NOT NULL DEFAULT 'd1',
    updated_at INTEGER NOT NULL,
    PRIMARY KEY (user_id, object_key),
    FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS sync_chunks (
    user_id TEXT NOT NULL,
    object_key TEXT NOT NULL,
    chunk_index INTEGER NOT NULL,
    data BLOB NOT NULL,
    PRIMARY KEY (user_id, object_key, chunk_index),
    FOREIGN KEY (user_id, object_key) REFERENCES sync_objects(user_id, object_key) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS app_releases (
    channel TEXT PRIMARY KEY,
    version TEXT NOT NULL,
    manifest_json TEXT NOT NULL,
    updated_at INTEGER NOT NULL
);

-- V2 is additive. Existing users stay on the legacy protocol until both proofs succeed.
CREATE TABLE IF NOT EXISTS email_challenges (
    email_key TEXT PRIMARY KEY,
    id TEXT UNIQUE NOT NULL,
    proof TEXT NOT NULL,
    expires INTEGER NOT NULL,
    resend INTEGER NOT NULL,
    attempts INTEGER NOT NULL DEFAULT 0,
    delivered INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS send_limits (
    scope TEXT PRIMARY KEY,
    window INTEGER NOT NULL,
    used INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS accounts (
    user_id TEXT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
    verified_at INTEGER NOT NULL,
    bound INTEGER NOT NULL DEFAULT 0,
    snapshot TEXT,
    previous_snapshot TEXT
);
CREATE TABLE IF NOT EXISTS account_sessions (
    id TEXT PRIMARY KEY REFERENCES sessions(id) ON DELETE CASCADE,
    vault_access INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS account_events (
    id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    device TEXT NOT NULL,
    kind TEXT NOT NULL,
    happened_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS account_event_order ON account_events(user_id, happened_at DESC);
CREATE TABLE IF NOT EXISTS snapshot_stages (
    id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    session_id TEXT NOT NULL,
    base_revision INTEGER NOT NULL,
    started_at INTEGER NOT NULL
);

-- Opaque ciphertext digests only. Keep these rows until neither the current nor
-- previous committed snapshot nor a pending upload can reference the part.
CREATE TABLE IF NOT EXISTS snapshot_parts (
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    snapshot TEXT NOT NULL,
    object_key TEXT NOT NULL,
    PRIMARY KEY (user_id, snapshot, object_key)
);
CREATE INDEX IF NOT EXISTS snapshot_part_refs ON snapshot_parts(user_id,object_key);
CREATE INDEX IF NOT EXISTS stage_owner ON snapshot_stages(user_id, started_at);
CREATE INDEX IF NOT EXISTS object_age ON sync_objects(user_id, updated_at);
CREATE INDEX IF NOT EXISTS code_expiry ON email_challenges(expires);
CREATE INDEX IF NOT EXISTS limiter_expiry ON send_limits(window);

-- RC4.3.0. Additive and repeatable, including on a populated V2 database.
-- Compatibility only. Leave empty. The isolated portal uses admin_owners.
CREATE TABLE IF NOT EXISTS service_admins (
    user_id TEXT PRIMARY KEY NOT NULL REFERENCES accounts(user_id) ON DELETE CASCADE
);
CREATE TABLE IF NOT EXISTS storage_policy (
    id INTEGER PRIMARY KEY CHECK(id=1),
    default_bytes INTEGER NOT NULL CHECK(default_bytes BETWEEN 0 AND 9007199254740991),
    revision INTEGER NOT NULL DEFAULT 0
);
INSERT OR IGNORE INTO storage_policy(id,default_bytes) VALUES (1,100000000);
CREATE TABLE IF NOT EXISTS storage_overrides (
    user_id TEXT PRIMARY KEY NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    limit_bytes INTEGER NOT NULL CHECK(limit_bytes BETWEEN 0 AND 9007199254740991)
);
CREATE TABLE IF NOT EXISTS storage_changes (
    revision INTEGER PRIMARY KEY,
    change_id TEXT NOT NULL UNIQUE,
    actor TEXT NOT NULL,
    target TEXT,
    old_bytes INTEGER,
    new_bytes INTEGER,
    changed_at INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS storage_reservations (
    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
    object_key TEXT NOT NULL,
    lease TEXT NOT NULL UNIQUE,
    growth INTEGER NOT NULL CHECK(growth>=0),
    expires_at INTEGER NOT NULL,
    PRIMARY KEY (user_id,object_key)
);
CREATE INDEX IF NOT EXISTS reservation_expiry ON storage_reservations(user_id,expires_at);
CREATE INDEX IF NOT EXISTS user_created ON users(created_at DESC,id);
CREATE INDEX IF NOT EXISTS user_ref ON users(substr(replace(id,'-',''),1,12));

-- Each physical ciphertext key counts once, even when two snapshots share
-- the same part. A staged D1 chunk set is covered by its upload reservation.
CREATE VIEW IF NOT EXISTS storage_usage AS
SELECT u.id AS user_id, COALESCE(o.limit_bytes,p.default_bytes) AS limit_bytes,
       o.limit_bytes AS override_bytes,
       COALESCE((SELECT SUM(byte_length) FROM sync_objects s
                 WHERE s.user_id=u.id AND s.storage_kind<>'staging'),0) AS used_bytes,
       COALESCE((SELECT SUM(growth) FROM storage_reservations r
                 WHERE r.user_id=u.id AND r.expires_at>unixepoch()),0) AS reserved_bytes
FROM users u JOIN storage_policy p ON p.id=1
LEFT JOIN storage_overrides o ON o.user_id=u.id;

-- RC4.3.1. Keep service_admins empty, including during rollback. Management
-- credentials, challenges and sessions are isolated from all account logins.
CREATE TABLE IF NOT EXISTS admin_owners (
    slot INTEGER PRIMARY KEY CHECK(slot=1),
    user_id TEXT NOT NULL UNIQUE REFERENCES accounts(user_id) ON DELETE CASCADE,
    salt TEXT NOT NULL CHECK(length(salt)=32),
    verify_key TEXT NOT NULL CHECK(length(verify_key)=64)
);
CREATE TABLE IF NOT EXISTS admin_nonces (
    digest TEXT PRIMARY KEY NOT NULL,
    user_id TEXT NOT NULL REFERENCES admin_owners(user_id) ON DELETE CASCADE,
    expires_at INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS admin_sessions (
    id TEXT PRIMARY KEY NOT NULL,
    user_id TEXT NOT NULL REFERENCES admin_owners(user_id) ON DELETE CASCADE,
    key_id TEXT NOT NULL,
    token_hash TEXT NOT NULL UNIQUE,
    created_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS admin_nonce_expiry ON admin_nonces(expires_at);
CREATE INDEX IF NOT EXISTS admin_session_expiry ON admin_sessions(expires_at);
CREATE TABLE IF NOT EXISTS admin_trials (
    digest TEXT PRIMARY KEY NOT NULL,
    user_id TEXT NOT NULL REFERENCES admin_owners(user_id) ON DELETE CASCADE,
    ip_hash TEXT NOT NULL,
    attempted_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS admin_trial_age ON admin_trials(attempted_at);
