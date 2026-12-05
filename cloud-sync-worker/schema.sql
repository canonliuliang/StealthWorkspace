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
