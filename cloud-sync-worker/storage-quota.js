// Do the admission check and reservation in one SQLite write. Two concurrent
// requests must not both spend the same headroom. The per-key lock also covers
// replacements and V1 deletes, so a shrink is never credited before it commits.
export async function reserveStorage(db, user, key, bytes, digest = null) {
  if (!Number.isSafeInteger(bytes) || bytes<0) throw new Error("Invalid storage length");
  const lease = crypto.randomUUID();
  const result = await db.prepare(
    "INSERT INTO storage_reservations(user_id,object_key,lease,growth,expires_at) " +
    "SELECT q.user_id,?1,?2,MAX(0,?3-COALESCE(o.byte_length,0)),unixepoch()+1800 " +
    "FROM storage_usage q LEFT JOIN sync_objects o ON o.user_id=q.user_id AND o.object_key=?1 " +
    "WHERE q.user_id=?4 AND (o.object_key IS NULL OR (o.storage_kind IN ('r2','d1') " +
    "AND (?5 IS NULL OR o.sha256=?5))) " +
    "AND (?3<=COALESCE(o.byte_length,0) OR q.used_bytes+q.reserved_bytes+?3-COALESCE(o.byte_length,0)<=q.limit_bytes) " +
    "ON CONFLICT(user_id,object_key) DO UPDATE SET lease=excluded.lease,growth=excluded.growth,expires_at=excluded.expires_at " +
    "WHERE storage_reservations.expires_at<=unixepoch()"
  ).bind(key,lease,bytes,user,digest).run();
  if (!result.meta.changes) {
    const reason = await db.prepare(
      "SELECT EXISTS(SELECT 1 FROM storage_reservations r WHERE r.user_id=q.user_id AND r.object_key=?1 " +
      "AND r.expires_at>unixepoch()) AS busy,o.sha256,o.storage_kind FROM storage_usage q " +
      "LEFT JOIN sync_objects o ON o.user_id=q.user_id AND o.object_key=?1 WHERE q.user_id=?2"
    ).bind(key,user).first();
    if (!reason) throw new Error("Storage policy unavailable");
    if (reason.busy) return {error:"busy"};
    if (reason.storage_kind==="retiring" || (digest && reason.sha256 && reason.sha256!==digest)) return {error:"conflict"};
    return {error:"quota"};
  }
  const release = db.prepare("DELETE FROM storage_reservations WHERE lease=?").bind(lease);
  return {
    // Missing/reclaimed leases fail the NOT NULL constraint, rolling the whole
    // batch back. Publishing metadata and releasing its hold are atomic.
    metadata(sha,chunks,kind,now) {
      return db.prepare(
        "INSERT OR REPLACE INTO sync_objects(user_id,object_key,byte_length,sha256,chunk_count,storage_kind,updated_at) " +
        "VALUES((SELECT user_id FROM storage_reservations WHERE lease=? AND expires_at>unixepoch()),?,?,?,?,?,?)"
      ).bind(lease,key,bytes,sha,chunks,kind,now);
    },
    async commit(operations) {
      await db.batch([...operations,release]);
    },
    async ownsUnpublishedKey() {
      return !!await db.prepare(
        "SELECT 1 FROM storage_reservations r WHERE r.lease=? AND r.expires_at>unixepoch()+60 " +
        "AND NOT EXISTS(SELECT 1 FROM sync_objects o WHERE o.user_id=r.user_id AND o.object_key=r.object_key)"
      ).bind(lease).first();
    },
    async cancel() {
      try { await release.run(); }
      catch { console.warn("storage reservation cleanup deferred"); }
    }
  };
}

export async function storageFor(db,user) {
  const usage = await db.prepare(
    "SELECT used_bytes AS usedBytes,limit_bytes AS limitBytes FROM storage_usage WHERE user_id=?"
  ).bind(user).first();
  if (!usage) throw new Error("Storage policy unavailable");
  return {usedBytes:usage.usedBytes,limitBytes:usage.limitBytes};
}
