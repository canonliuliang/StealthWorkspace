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
