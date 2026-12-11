// Stealth Cloud Sync Worker — Zero-Knowledge E2EE Sync API (Cloudflare Workers + D1 + optional R2)
// Never receives plaintext master passwords, SyncKeys, bookmarks, or media.

const CHUNK_SIZE = 512 * 1024; // 512 KiB per D1 chunk (safe under D1 row limits)
const MAX_META_BYTES = 16 * 1024 * 1024; // 16 MiB for sealed manifest/catalog
const MAX_D1_BLOB_BYTES = 25 * 1024 * 1024; // 25 MiB per blob in D1 fallback mode (unlimited in R2)
const SESSION_TTL_SECONDS = 30 * 24 * 3600; // 30 days
const MAX_FAILED_LOGINS = 8;
const LOCKOUT_SECONDS = 300;
const BLOB_NAME_RE = /^[A-Za-z0-9._-]{1,128}\.svault$/i;
const SESSION_ID_RE = /^[A-Za-z0-9_-]{8,64}$/;
const HEX_RE = /^[0-9a-fA-F]+$/;

const ALLOWED_RELEASE_PREFIX = "https://github.com/canonliuliang/StealthWorkspace/releases/download/";
const VALID_UPDATE_RIDS = new Set(["win-x64", "win-arm64"]);

function json(data, status = 200, extraHeaders = {}) {
  return new Response(JSON.stringify(data), {
    status,
    headers: {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "no-store",
      "x-content-type-options": "nosniff",
      ...extraHeaders,
    },
  });
}

function errorJson(message, status = 400, code = "bad_request") {
  return json({ ok: false, code, error: message }, status);
}

function bytesToHex(bytes) {
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

function hexToBytes(hex) {
  if (!hex || hex.length % 2 !== 0 || !HEX_RE.test(hex)) return null;
  const out = new Uint8Array(hex.length / 2);
  for (let i = 0; i < out.length; i++) {
    out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return out;
}

function randomHex(lengthBytes) {
  const buf = new Uint8Array(lengthBytes);
  crypto.getRandomValues(buf);
  return bytesToHex(buf);
}

async function sha256Hex(bytes) {
  const digest = await crypto.subtle.digest("SHA-256", bytes);
  return bytesToHex(new Uint8Array(digest));
}

async function hmacSha256(secret, message) {
  const enc = new TextEncoder();
  const key = await crypto.subtle.importKey(
    "raw",
    enc.encode(secret),
    { name: "HMAC", hash: "SHA-256" },
    false,
    ["sign", "verify"]
  );
  const sig = await crypto.subtle.sign("HMAC", key, enc.encode(message));
  return new Uint8Array(sig);
}

async function verifyHmacHex(secret, message, expectedHex) {
  const expected = hexToBytes(expectedHex);
  if (!expected || expected.length !== 32) return false;
  const enc = new TextEncoder();
  const key = await crypto.subtle.importKey(
    "raw",
    enc.encode(secret),
    { name: "HMAC", hash: "SHA-256" },
    false,
    ["verify"]
  );
  return crypto.subtle.verify("HMAC", key, expected, enc.encode(message));
}

async function computeServerVerifier(authHashHex, serverSaltHex) {
  const authBytes = hexToBytes(authHashHex);
  const saltBytes = hexToBytes(serverSaltHex);
  if (!authBytes || !saltBytes) throw new Error("Invalid hex material");
  const baseKey = await crypto.subtle.importKey("raw", authBytes, "PBKDF2", false, ["deriveBits"]);
  const derived = await crypto.subtle.deriveBits(
    { name: "PBKDF2", hash: "SHA-256", salt: saltBytes, iterations: 100000 },
    baseKey,
    256
  );
  return bytesToHex(new Uint8Array(derived));
}

async function timingSafeHexEqual(secret, hexA, hexB) {
  // Compare via HMAC verification under a per-worker secret so comparison is constant-time in Web Crypto.
  const sigA = await hmacSha256(secret, "cmp:" + hexA.toLowerCase());
  const sigB = await hmacSha256(secret, "cmp:" + hexB.toLowerCase());
  if (sigA.length !== sigB.length) return false;
  let diff = 0;
  for (let i = 0; i < sigA.length; i++) diff |= sigA[i] ^ sigB[i];
  return diff === 0;
}

function normalizeEmail(raw) {
  if (typeof raw !== "string") return null;
  const email = raw.trim().toLowerCase();
  if (email.length < 5 || email.length > 254 || !email.includes("@")) return null;
  const parts = email.split("@");
  if (parts.length !== 2 || !parts[0] || !parts[1].includes(".")) return null;
  return email;
}

class BodyTooLarge extends Error {}

async function readLimitedBytes(request, limit) {
  if (Number(request.headers.get("content-length")) > limit) throw new BodyTooLarge();
  const reader = request.body?.getReader();
  if (!reader) return new Uint8Array();
  const chunks = [];
  let size = 0;
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      size += value.byteLength;
      if (size > limit) {
        await reader.cancel();
        throw new BodyTooLarge();
      }
      chunks.push(value);
    }
  } finally { reader.releaseLock(); }
  const bytes = new Uint8Array(size);
  let offset = 0;
  for (const chunk of chunks) {
    bytes.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return bytes;
}

async function readJson(request, maxBytes = 65536) {
  const bytes = await readLimitedBytes(request, maxBytes);
  return JSON.parse(new TextDecoder().decode(bytes));
}

function sanitizeAppVersion(raw) {
  if (typeof raw !== "string") return "";
  return raw.trim().replace(/[^\w.\-\s()]/g, "").slice(0, 32);
}

// Reserve one attempt before starting the expensive verifier. D1 serializes the
// conditional update, including requests handled by different Worker instances.
export async function reserveAuthAttempt(db, userId, verifier, now) {
  const result = await db.prepare(
    `UPDATE users SET
       locked_until = CASE WHEN failed_attempts + 1 >= ? THEN ? ELSE 0 END,
       failed_attempts = (failed_attempts + 1) % ?
     WHERE id = ? AND auth_verifier = ? AND locked_until <= ?`
  ).bind(MAX_FAILED_LOGINS, now + LOCKOUT_SECONDS, MAX_FAILED_LOGINS, userId, verifier, now).run();
  return result.meta.changes === 1;
}

async function issueSession(env, userId, deviceId, deviceName, appVersion, verifier) {
  const now = Math.floor(Date.now() / 1000);
  const expiresAt = now + SESSION_TTL_SECONDS;
  const sessionId = crypto.randomUUID();
  const nonce = randomHex(24);
  const payload = `${sessionId}.${userId}.${expiresAt}.${nonce}`;
  const sig = bytesToHex(await hmacSha256(env.TOKEN_SECRET, payload));
  const token = `${payload}.${sig}`;
  const tokenHash = await sha256Hex(new TextEncoder().encode(token));
  const cleanDeviceId = String(deviceId || "unknown").trim().slice(0, 64) || "unknown";
  const cleanDeviceName = String(deviceName || "Windows").trim().slice(0, 64) || "Windows";
  const cleanAppVersion = sanitizeAppVersion(appVersion);

  const db = env.SYNC_DB;
  const results = await db.batch([
    db.prepare("UPDATE users SET failed_attempts = 0, locked_until = 0, updated_at = ? WHERE id = ? AND auth_verifier = ?")
      .bind(now, userId, verifier),
    db.prepare(`DELETE FROM sessions WHERE user_id = ? AND (expires_at <= ? OR (device_id = ? AND device_id != 'unknown'))
                AND EXISTS (SELECT 1 FROM users WHERE id = ? AND auth_verifier = ?)`)
      .bind(userId, now, cleanDeviceId, userId, verifier),
    db.prepare(`INSERT INTO sessions (id, user_id, device_id, device_name, token_hash, expires_at, created_at, last_seen_at, app_version)
                SELECT ?, id, ?, ?, ?, ?, ?, ?, ? FROM users WHERE id = ? AND auth_verifier = ?`)
      .bind(sessionId, cleanDeviceId, cleanDeviceName, tokenHash, expiresAt, now, now, cleanAppVersion, userId, verifier)
  ]);
  if (results[2].meta.changes !== 1) return null;

  return { token, sessionId, expiresAtUtc: new Date(expiresAt * 1000).toISOString() };
}

async function authenticate(request, env) {
  const auth = request.headers.get("authorization") || "";
  if (!auth.startsWith("Bearer ")) return null;
  const token = auth.slice(7).trim();
  const parts = token.split(".");
  if (parts.length !== 5) return null;
  const [sessionId, userId, expStr, nonce, sigHex] = parts;
  const exp = Number(expStr);
  const now = Math.floor(Date.now() / 1000);
  if (!Number.isFinite(exp) || exp <= now) return null;

  const payload = `${sessionId}.${userId}.${expStr}.${nonce}`;
  if (!(await verifyHmacHex(env.TOKEN_SECRET, payload, sigHex))) return null;

  const tokenHash = await sha256Hex(new TextEncoder().encode(token));
  const row = await env.SYNC_DB.prepare(
    "SELECT s.id, s.user_id, s.device_id, s.device_name, s.token_hash, s.last_seen_at, s.app_version, u.email, u.revision, u.updated_at AS user_updated_at FROM sessions s JOIN users u ON u.id = s.user_id WHERE s.id = ? AND s.user_id = ? AND s.expires_at > ?"
  )
    .bind(sessionId, userId, now)
    .first();
  if (!row) return null;
  if (!(await timingSafeHexEqual(env.TOKEN_SECRET, row.token_hash, tokenHash))) return null;

  const headerVer = sanitizeAppVersion(request.headers.get("x-stealth-app-version") || "");
  const lastSeen = Number(row.last_seen_at || 0);
  const currentVer = typeof row.app_version === "string" ? row.app_version : "";
  if (now - lastSeen >= 60 || (headerVer && headerVer !== currentVer)) {
    const nextVer = headerVer || currentVer;
    await env.SYNC_DB.prepare("UPDATE sessions SET last_seen_at = ?, app_version = ? WHERE id = ?")
      .bind(now, nextVer, row.id)
      .run()
      .catch(() => {});
  }

  return {
    sessionId: row.id,
    userId: row.user_id,
    deviceId: row.device_id,
    deviceName: row.device_name,
    email: row.email,
    revision: row.revision,
    userUpdatedAt: Number(row.user_updated_at || 0),
  };
}

async function listActiveDevices(env, userId, currentSessionId) {
  const now = Math.floor(Date.now() / 1000);
  const { results } = await env.SYNC_DB.prepare(
    "SELECT id, device_id, device_name, app_version, created_at, last_seen_at, expires_at FROM sessions WHERE user_id = ? AND expires_at > ? ORDER BY last_seen_at DESC, created_at DESC"
  )
    .bind(userId, now)
    .all();

  const devices = (results || []).map((r) => {
    const createdSec = Number(r.created_at || 0);
    const seenSec = Number(r.last_seen_at || 0) || createdSec;
    const expSec = Number(r.expires_at || 0);
    return {
      sessionId: r.id,
      deviceId: r.device_id || "",
      deviceName: r.device_name || "Windows",
      appVersion: r.app_version || "",
      createdAtUtc: createdSec > 0 ? new Date(createdSec * 1000).toISOString() : null,
      lastSeenAtUtc: seenSec > 0 ? new Date(seenSec * 1000).toISOString() : null,
      expiresAtUtc: expSec > 0 ? new Date(expSec * 1000).toISOString() : null,
      isCurrent: r.id === currentSessionId,
    };
  });

  devices.sort((a, b) => {
    if (a.isCurrent !== b.isCurrent) return a.isCurrent ? -1 : 1;
    return String(b.lastSeenAtUtc || "").localeCompare(String(a.lastSeenAtUtc || ""));
  });
  return devices;
}

async function putObject(env, userId, objectKey, request, maxBytes) {
  const now = Math.floor(Date.now() / 1000);
  const r2Key = `u/${userId}/${objectKey}`;

  if (env.SYNC_R2) {
    const contentLen = Number(request.headers.get("content-length") || "0");
    if (maxBytes && contentLen > maxBytes) return { error: errorJson("对象超过大小限制。", 413, "payload_too_large") };
    const claimed = request.headers.get("x-stealth-sha256");
    if (claimed !== null && !/^[0-9a-f]{64}$/i.test(claimed))
      return { error: errorJson("对象校验值无效。", 400, "invalid_checksum") };
    const body = maxBytes ? await readLimitedBytes(request, maxBytes) : request.body;
    const sha = claimed?.toLowerCase() || (maxBytes ? await sha256Hex(body) : "");
    const putRes = await env.SYNC_R2.put(r2Key, body, sha ? { sha256: sha } : undefined);
    if (!putRes) throw new Error("R2 write not confirmed");
    const length = putRes.size;
    await env.SYNC_DB.prepare(
      "INSERT OR REPLACE INTO sync_objects (user_id, object_key, byte_length, sha256, chunk_count, storage_kind, updated_at) VALUES (?, ?, ?, ?, 0, 'r2', ?)"
    )
      .bind(userId, objectKey, length, sha, now)
      .run();
    return { length };
  }

  // D1 chunked binary fallback (works out-of-the-box on free D1 5GB with no R2 billing setup)
  const limit = maxBytes || MAX_D1_BLOB_BYTES;
  const bytes = await readLimitedBytes(request, limit);
  const sha = await sha256Hex(bytes);
  const chunkCount = Math.max(1, Math.ceil(bytes.byteLength / CHUNK_SIZE));

  const db = env.SYNC_DB;
  const metadata = db.prepare(
    "INSERT OR REPLACE INTO sync_objects (user_id, object_key, byte_length, sha256, chunk_count, storage_kind, updated_at) VALUES (?, ?, ?, ?, ?, 'd1', ?)"
  ).bind(userId, objectKey, bytes.byteLength, sha, chunkCount, now);
  const removeOld = db.prepare("DELETE FROM sync_chunks WHERE user_id = ? AND object_key = ?").bind(userId, objectKey);
  const insert = db.prepare("INSERT INTO sync_chunks (user_id, object_key, chunk_index, data) VALUES (?, ?, ?, ?)");
  // The D1 binding expands BLOB parameters into JS arrays. Bound each batch
  // independently and keep staged chunks inaccessible until the final transaction.
  const batchSize = 2;
  function chunks(key, first) {
    const rows = [];
    for (let i = first; i < Math.min(chunkCount, first + batchSize); i++) {
      rows.push(insert.bind(userId, key, i, bytes.subarray(i * CHUNK_SIZE, (i + 1) * CHUNK_SIZE)));
    }
    return rows;
  }
  if (chunkCount <= batchSize) {
    await db.batch([removeOld, metadata, ...chunks(objectKey, 0)]);
  } else {
    const stage = "staging/" + crypto.randomUUID();
    const releaseStage = db.prepare("DELETE FROM sync_objects WHERE user_id = ? AND object_key = ?").bind(userId, stage);
    await db.batch([
      db.prepare("DELETE FROM sync_objects WHERE user_id = ? AND storage_kind = 'staging' AND updated_at < ?").bind(userId, now - 86400),
      db.prepare("INSERT INTO sync_objects (user_id,object_key,byte_length,sha256,chunk_count,storage_kind,updated_at) VALUES (?,?,0,'',0,'staging',?)")
        .bind(userId, stage, now)
    ]);
    try {
      for (let first = 0; first < chunkCount; first += batchSize) await db.batch(chunks(stage, first));
      await db.batch([removeOld, metadata,
        db.prepare("UPDATE sync_chunks SET object_key = ? WHERE user_id = ? AND object_key = ?").bind(objectKey, userId, stage),
        releaseStage]);
    } catch (err) {
      // Cascading deletion releases partial chunks. Interrupted cleanup is
      // recovered on the next staged upload for this user.
      try { await releaseStage.run(); } catch { /* Retry on the next staged upload. */ }
      throw err;
    }
  }
  return { length: bytes.byteLength, sha };
}

async function getObject(env, userId, objectKey, headOnly = false) {
  const meta = await env.SYNC_DB.prepare(
    "SELECT byte_length, sha256, chunk_count, storage_kind FROM sync_objects WHERE user_id = ? AND object_key = ?"
  )
    .bind(userId, objectKey)
    .first();

  if (!meta) {
    // Also probe R2 directly if bound
    if (env.SYNC_R2) {
      const r2Key = `u/${userId}/${objectKey}`;
      const r2Obj = headOnly ? await env.SYNC_R2.head(r2Key) : await env.SYNC_R2.get(r2Key);
      if (r2Obj) {
        return new Response(headOnly ? null : r2Obj.body, {
          status: 200,
          headers: {
            "content-type": "application/octet-stream",
            "content-length": String(r2Obj.size),
            "cache-control": "no-store",
          },
        });
      }
    }
    return new Response(null, { status: 404 });
  }

  const headers = { "content-type": "application/octet-stream", "content-length": String(meta.byte_length),
    "x-stealth-sha256": meta.sha256 || "", "cache-control": "no-store" };
  if (meta.storage_kind === "r2") {
    if (!env.SYNC_R2) return errorJson("对象存储暂不可用。", 503, "storage_unavailable");
    const key = `u/${userId}/${objectKey}`;
    const object = headOnly ? await env.SYNC_R2.head(key) : await env.SYNC_R2.get(key);
    if (!object) return new Response(null, { status: 404 });
    const checksum = object.checksums?.sha256;
    const verifiedSha = checksum ? bytesToHex(new Uint8Array(checksum)) : "";
    if (object.size !== meta.byte_length || (verifiedSha && verifiedSha !== meta.sha256))
      return errorJson("对象与存储记录不符。", 503, "storage_inconsistent");
    // Older bucket entries may have only a caller-supplied hash in D1.
    headers["x-stealth-sha256"] = verifiedSha;
    return new Response(headOnly ? null : object.body, { headers });
  }
  const invalid = () => errorJson("对象分块不完整或已变更，请重试。", 503, "storage_inconsistent");
  const expected = Math.max(1, Math.ceil(meta.byte_length / CHUNK_SIZE));
  if (meta.storage_kind !== "d1" || !Number.isSafeInteger(meta.byte_length) || meta.byte_length < 0 ||
      meta.byte_length > MAX_D1_BLOB_BYTES || meta.chunk_count !== expected) return invalid();

  const db = env.SYNC_DB;
  const stats = await db.prepare(
    "SELECT COUNT(*) AS n, SUM(length(data)) AS bytes, MIN(chunk_index) AS first_idx, MAX(chunk_index) AS last_idx FROM sync_chunks WHERE user_id = ? AND object_key = ?"
  ).bind(userId, objectKey).first();
  if (stats.n !== expected || stats.bytes !== meta.byte_length || stats.first_idx !== 0 || stats.last_idx !== expected - 1)
    return invalid();
  if (headOnly) return new Response(null, { headers });
  const assembled = new Uint8Array(meta.byte_length);
  for (let first = 0; first < expected; first += 2) {
    const { results } = await db.prepare(
      "SELECT chunk_index, data FROM sync_chunks WHERE user_id = ? AND object_key = ? AND chunk_index >= ? AND chunk_index < ? ORDER BY chunk_index"
    ).bind(userId, objectKey, first, first + 2).all();
    if (results.length !== Math.min(2, expected - first)) return invalid();
    for (let i = 0; i < results.length; i++) {
      const {chunk_index, data} = results[i];
      const offset = (first + i) * CHUNK_SIZE;
      if (chunk_index !== first + i || data.length !== Math.min(CHUNK_SIZE, assembled.length - offset)) return invalid();
      assembled.set(data, offset);
    }
  }
  // Concurrent replacement can span the bounded reads. Verify the original
  // snapshot before sending any bytes with its digest.
  if (await sha256Hex(assembled) !== meta.sha256) return invalid();
  return new Response(assembled, { headers });
}

async function deleteObject(env, userId, objectKey) {
  const db = env.SYNC_DB;
  const meta = await db.prepare("SELECT storage_kind FROM sync_objects WHERE user_id = ? AND object_key = ?")
    .bind(userId, objectKey).first();
  if (meta?.storage_kind === "r2" && !env.SYNC_R2)
    return errorJson("对象存储暂不可用。", 503, "storage_unavailable");
  if (env.SYNC_R2) {
    try { await env.SYNC_R2.delete(`u/${userId}/${objectKey}`); }
    catch { return errorJson("对象删除尚未完成，请重试。", 503, "storage_unavailable"); }
  }
  await db.batch([
    db.prepare("DELETE FROM sync_chunks WHERE user_id = ? AND object_key = ?").bind(userId, objectKey),
    db.prepare("DELETE FROM sync_objects WHERE user_id = ? AND object_key = ?").bind(userId, objectKey)
  ]);
  return new Response(null, { status: 204 });
}

export default {
  async fetch(request, env) {
    try {
      const url = new URL(request.url);
      const path = url.pathname;
      const method = request.method.toUpperCase();

      if (path === "/health" && method === "GET") {
        return json({
          ok: true,
          service: "stealth-cloud-sync",
          version: 4,
          storage: env.SYNC_R2 ? "r2" : "d1",
          maxBlobBytes: env.SYNC_R2 ? 0 : MAX_D1_BLOB_BYTES,
          updatesFeed: true,
          updatesProxy: true,
          deviceManagement: true,
        });
      }

      // --- Accelerated release package streaming proxy (strictly locked to official GitHub releases) ---
      if ((path.startsWith("/v1/updates/download/") || path.startsWith("/v1/updates/installer/")) && (method === "GET" || method === "HEAD")) {
        const isInstaller = path.startsWith("/v1/updates/installer/");
        const rid = path.slice(isInstaller ? "/v1/updates/installer/".length : "/v1/updates/download/".length).trim().toLowerCase();
        if (!VALID_UPDATE_RIDS.has(rid)) {
          return errorJson("不支持的目标架构。", 400, "invalid_runtime");
        }
        const row = await env.SYNC_DB.prepare(
          "SELECT manifest_json FROM app_releases WHERE channel = 'latest'"
        ).first();
        if (!row || !row.manifest_json) {
          return errorJson("尚未发布在线更新清单。", 404, "no_release");
        }
        let manifest;
        try { manifest = JSON.parse(row.manifest_json); } catch { return errorJson("更新清单解析失败。", 500, "invalid_manifest"); }
        const pkg = manifest?.packages?.[rid];
        const upstreamUrl = isInstaller
          ? (pkg?.installerUpstreamUrl || pkg?.installerUrl)
          : (pkg?.directUrl || pkg?.upstreamUrl || pkg?.url);
        if (typeof upstreamUrl !== "string" || !upstreamUrl.startsWith(ALLOWED_RELEASE_PREFIX)) {
          return errorJson("当前版本未配置合法的官方发行包上游地址。", 404, "no_upstream_asset");
        }
        const upstreamResp = await fetch(upstreamUrl, {
          method,
          redirect: "follow",
          headers: { "user-agent": "StealthWorkspace-UpdateProxy/3" },
        });
        if (!upstreamResp.ok) {
          return errorJson(`上游发行包拉取失败（HTTP ${upstreamResp.status}）。`, 502, "upstream_error");
        }
        const headers = new Headers();
        headers.set("content-type", isInstaller ? "application/vnd.microsoft.portable-executable" : "application/zip");
        const contentLen = upstreamResp.headers.get("content-length");
        if (contentLen) headers.set("content-length", contentLen);
        const expectedSha = isInstaller ? pkg?.installerSha256 : pkg?.sha256;
        if (expectedSha) headers.set("x-stealth-sha256", expectedSha);
        headers.set("cache-control", "public, max-age=300");
        headers.set("x-content-type-options", "nosniff");
        const filename = upstreamUrl.split("/").pop() || (isInstaller ? `Stealth-Setup-${rid}.exe` : `Stealth-${rid}.zip`);
        headers.set("content-disposition", `attachment; filename="${filename.replace(/[^A-Za-z0-9._-]/g, "_")}"`);
        return new Response(method === "HEAD" ? null : upstreamResp.body, {
          status: 200,
          headers,
        });
      }

      // --- Public app update feed (and admin publish endpoint) ---
      if (path === "/v1/updates/latest.json") {
        if (method === "GET") {
          const row = await env.SYNC_DB.prepare(
            "SELECT manifest_json FROM app_releases WHERE channel = 'latest'"
          ).first();
          if (!row || !row.manifest_json) {
            return errorJson("尚未发布在线更新清单。", 404, "no_release");
          }
          return new Response(row.manifest_json, {
            status: 200,
            headers: {
              "content-type": "application/json; charset=utf-8",
              "cache-control": "public, max-age=120",
              "x-content-type-options": "nosniff",
            },
          });
        }
        if (method === "PUT") {
          const expectedToken = typeof env.UPDATE_PUBLISH_TOKEN === "string" ? env.UPDATE_PUBLISH_TOKEN.trim() : "";
          if (!expectedToken) {
            return errorJson("服务端未配置更新发布令牌。", 503, "publish_disabled");
          }
          const auth = request.headers.get("authorization") || "";
          const provided = auth.startsWith("Bearer ") ? auth.slice(7).trim() : "";
          const providedHash = await sha256Hex(new TextEncoder().encode(provided));
          const expectedHash = await sha256Hex(new TextEncoder().encode(expectedToken));
          if (!provided || !(await timingSafeHexEqual(env.TOKEN_SECRET, providedHash, expectedHash))) {
            return errorJson("更新发布令牌无效。", 401, "unauthorized");
          }

          const body = await readJson(request, 65536);
          const version = typeof body?.version === "string" ? body.version.trim() : "";
          if (!version || version.length > 64) {
            return errorJson("缺少有效的 version 字段。", 400);
          }
          if (body?.packages && typeof body.packages === "object") {
            for (const [rid, pkg] of Object.entries(body.packages)) {
              if (!pkg || typeof pkg !== "object") continue;
              for (const urlField of ["url", "directUrl", "upstreamUrl", "installerUrl", "installerUpstreamUrl"]) {
                if (pkg[urlField] && (typeof pkg[urlField] !== "string" || !pkg[urlField].startsWith("https://"))) {
                  return errorJson(`架构 ${rid} 的 ${urlField} 必须使用 HTTPS。`, 400);
                }
              }
              if (pkg.sha256 && (typeof pkg.sha256 !== "string" || pkg.sha256.length !== 64 || !HEX_RE.test(pkg.sha256))) {
                return errorJson(`架构 ${rid} 的 SHA-256 格式无效。`, 400);
              }
              if (pkg.installerSha256 && (typeof pkg.installerSha256 !== "string" || pkg.installerSha256.length !== 64 || !HEX_RE.test(pkg.installerSha256))) {
                return errorJson(`架构 ${rid} 的安装包 SHA-256 格式无效。`, 400);
              }
            }
          }

          const now = Math.floor(Date.now() / 1000);
          const serialized = JSON.stringify(body);
          await env.SYNC_DB.prepare(
            "INSERT OR REPLACE INTO app_releases (channel, version, manifest_json, updated_at) VALUES ('latest', ?, ?, ?)"
          )
            .bind(version, serialized, now)
            .run();
          return json({ ok: true, version, updatedAt: now });
        }
      }

      // --- Auth endpoints ---
      if (path === "/v1/auth/kdf" && method === "POST") {
        const body = await readJson(request);
        const email = normalizeEmail(body?.email);
        if (!email) return errorJson("请输入有效的邮箱地址。", 400);

        const user = await env.SYNC_DB.prepare("SELECT kdf_salt, kdf_iterations FROM users WHERE email = ?")
          .bind(email)
          .first();
        if (user) {
          return json({ ok: true, kdfSaltHex: user.kdf_salt, kdfIterations: user.kdf_iterations });
        }
        // Anti-enumeration deterministic salt for non-existent emails
        const fake = await hmacSha256(env.TOKEN_SECRET, "fake-kdf-salt:" + email);
        return json({ ok: true, kdfSaltHex: bytesToHex(fake.subarray(0, 16)), kdfIterations: 600000 });
      }

      if (path === "/v1/auth/register" && method === "POST") {
        const body = await readJson(request);
        const email = normalizeEmail(body?.email);
        const kdfSaltHex = typeof body?.kdfSaltHex === "string" ? body.kdfSaltHex.trim() : "";
        const kdfIterations = Number(body?.kdfIterations || 600000);
        const authHashHex = typeof body?.authHashHex === "string" ? body.authHashHex.trim() : "";

        if (!email) return errorJson("请输入有效的邮箱地址。", 400);
        if (kdfSaltHex.length !== 32 || !HEX_RE.test(kdfSaltHex)) return errorJson("KDF 盐值格式无效。", 400);
        if (!Number.isInteger(kdfIterations) || kdfIterations < 100000 || kdfIterations > 2000000)
          return errorJson("KDF 迭代次数超出安全范围。", 400);
        if (authHashHex.length !== 64 || !HEX_RE.test(authHashHex)) return errorJson("鉴权哈希格式无效。", 400);

        const existing = await env.SYNC_DB.prepare("SELECT id FROM users WHERE email = ?").bind(email).first();
        if (existing) return errorJson("该邮箱已注册，请直接选择「登录已有账号」。", 409, "email_exists");

        const userId = crypto.randomUUID();
        const serverSalt = randomHex(16);
        const verifier = await computeServerVerifier(authHashHex, serverSalt);
        const now = Math.floor(Date.now() / 1000);

        await env.SYNC_DB.prepare(
          "INSERT INTO users (id, email, kdf_salt, kdf_iterations, server_salt, auth_verifier, revision, created_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, 0, ?, ?)"
        )
          .bind(userId, email, kdfSaltHex.toLowerCase(), kdfIterations, serverSalt, verifier, now, now)
          .run();

        const appVer = body?.appVersion || request.headers.get("x-stealth-app-version") || "";
        const session = await issueSession(env, userId, body?.deviceId, body?.deviceName, appVer, verifier);
        if (!session) return errorJson("凭据已更改，请重新登录。", 401, "invalid_credentials");
        return json({ ok: true, userId, email, sessionId: session.sessionId, accessToken: session.token, expiresAtUtc: session.expiresAtUtc }, 201);
      }

      if (path === "/v1/auth/login" && method === "POST") {
        const body = await readJson(request);
        const email = normalizeEmail(body?.email);
        const authHashHex = typeof body?.authHashHex === "string" ? body.authHashHex.trim() : "";
        if (!email || authHashHex.length !== 64 || !HEX_RE.test(authHashHex))
          return errorJson("邮箱或主密码不正确。", 401, "invalid_credentials");

        const user = await env.SYNC_DB.prepare(
          "SELECT id, email, server_salt, auth_verifier, failed_attempts, locked_until FROM users WHERE email = ?"
        )
          .bind(email)
          .first();
        if (!user) return errorJson("邮箱或主密码不正确。", 401, "invalid_credentials");

        const now = Math.floor(Date.now() / 1000);
        if (!(await reserveAuthAttempt(env.SYNC_DB, user.id, user.auth_verifier, now)))
          return errorJson("尝试次数过多，请稍后重试。", 429, "locked_out");

        const candidate = await computeServerVerifier(authHashHex, user.server_salt);
        const valid = await timingSafeHexEqual(env.TOKEN_SECRET, candidate, user.auth_verifier);
        if (!valid)
          return errorJson("邮箱或主密码不正确。", 401, "invalid_credentials");
        const appVer = body?.appVersion || request.headers.get("x-stealth-app-version") || "";
        const session = await issueSession(env, user.id, body?.deviceId, body?.deviceName, appVer, user.auth_verifier);
        if (!session) return errorJson("凭据已更改，请重新登录。", 401, "invalid_credentials");
        return json({ ok: true, userId: user.id, email: user.email, sessionId: session.sessionId, accessToken: session.token, expiresAtUtc: session.expiresAtUtc });
      }

      // --- Authenticated endpoints ---
      const session = await authenticate(request, env);
      if (!session) return errorJson("登录状态已过期或无效，请重新登录云端同步。", 401, "unauthorized");

      if (path === "/v1/auth/me" && method === "GET") {
        return json({
          ok: true,
          userId: session.userId,
          sessionId: session.sessionId,
          email: session.email,
          revision: session.revision,
          storage: env.SYNC_R2 ? "r2" : "d1",
          maxBlobBytes: env.SYNC_R2 ? 0 : MAX_D1_BLOB_BYTES,
        });
      }

      if (path === "/v1/auth/sessions" && method === "GET") {
        const devices = await listActiveDevices(env, session.userId, session.sessionId);
        return json({ ok: true, devices });
      }

      if (path === "/v1/auth/sessions/revoke-others" && method === "POST") {
        const res = await env.SYNC_DB.prepare("DELETE FROM sessions WHERE user_id = ? AND id != ?")
          .bind(session.userId, session.sessionId)
          .run();
        return json({ ok: true, revokedCount: Number(res?.meta?.changes || 0) });
      }

      if (path.startsWith("/v1/auth/sessions/") && method === "DELETE") {
        const targetId = decodeURIComponent(path.slice("/v1/auth/sessions/".length)).trim();
        if (!SESSION_ID_RE.test(targetId)) {
          return errorJson("设备会话标识无效。", 400, "invalid_session_id");
        }
        const res = await env.SYNC_DB.prepare("DELETE FROM sessions WHERE id = ? AND user_id = ?")
          .bind(targetId, session.userId)
          .run();
        const changes = Number(res?.meta?.changes || 0);
        if (changes === 0) {
          return errorJson("该设备会话不存在或已下线。", 404, "session_not_found");
        }
        return json({ ok: true, revokedSessionId: targetId, revokedCurrent: targetId === session.sessionId });
      }

      if (path === "/v1/sync/overview" && method === "GET") {
        const stats = await env.SYNC_DB.prepare(
          `SELECT
             COUNT(*) AS object_count,
             COALESCE(SUM(byte_length), 0) AS total_bytes,
             COALESCE(SUM(CASE WHEN object_key LIKE 'sync-v1/blobs/%' THEN 1 ELSE 0 END), 0) AS blob_count,
             COALESCE(SUM(CASE WHEN object_key LIKE 'sync-v1/blobs/%' THEN byte_length ELSE 0 END), 0) AS blob_bytes,
             COALESCE(SUM(CASE WHEN object_key NOT LIKE 'sync-v1/blobs/%' THEN byte_length ELSE 0 END), 0) AS meta_bytes,
             COALESCE(MAX(updated_at), 0) AS last_object_updated_at
           FROM sync_objects
           WHERE user_id = ? AND storage_kind <> 'staging'`
        )
          .bind(session.userId)
          .first();
        const devices = await listActiveDevices(env, session.userId, session.sessionId);
        const lastUpdatedSec = Math.max(Number(stats?.last_object_updated_at || 0), session.userUpdatedAt || 0);
        return json({
          ok: true,
          userId: session.userId,
          email: session.email,
          revision: Number(session.revision || 0),
          storage: env.SYNC_R2 ? "r2" : "d1",
          maxBlobBytes: env.SYNC_R2 ? 0 : MAX_D1_BLOB_BYTES,
          usage: {
            totalBytes: Number(stats?.total_bytes || 0),
            objectCount: Number(stats?.object_count || 0),
            blobCount: Number(stats?.blob_count || 0),
            blobBytes: Number(stats?.blob_bytes || 0),
            metaBytes: Number(stats?.meta_bytes || 0),
            lastUpdatedAtUtc: lastUpdatedSec > 0 ? new Date(lastUpdatedSec * 1000).toISOString() : null,
          },
          devices,
        });
      }

      if (path === "/v1/auth/logout" && method === "POST") {
        await env.SYNC_DB.prepare("DELETE FROM sessions WHERE id = ?").bind(session.sessionId).run();
        return json({ ok: true });
      }

      if (path === "/v1/auth/rotate" && method === "POST") {
        const body = await readJson(request);
        const currentAuthHashHex = typeof body?.currentAuthHashHex === "string" ? body.currentAuthHashHex.trim() : "";
        const newKdfSaltHex = typeof body?.newKdfSaltHex === "string" ? body.newKdfSaltHex.trim() : "";
        const newKdfIterations = Number(body?.newKdfIterations || 600000);
        const newAuthHashHex = typeof body?.newAuthHashHex === "string" ? body.newAuthHashHex.trim() : "";

        if (currentAuthHashHex.length !== 64 || !HEX_RE.test(currentAuthHashHex) ||
            newAuthHashHex.length !== 64 || !HEX_RE.test(newAuthHashHex) ||
            newKdfSaltHex.length !== 32 || !HEX_RE.test(newKdfSaltHex) ||
            !Number.isInteger(newKdfIterations) || newKdfIterations < 100000 || newKdfIterations > 2000000) {
          return errorJson("轮换参数无效。", 400);
        }

        const user = await env.SYNC_DB.prepare("SELECT server_salt, auth_verifier FROM users WHERE id = ?")
          .bind(session.userId)
          .first();
        if (!user) return errorJson("账号不存在。", 404);
        if (!(await reserveAuthAttempt(env.SYNC_DB, session.userId, user.auth_verifier, Math.floor(Date.now() / 1000))))
          return errorJson("尝试次数过多，请稍后重试。", 429, "locked_out");
        const check = await computeServerVerifier(currentAuthHashHex, user.server_salt);
        if (!(await timingSafeHexEqual(env.TOKEN_SECRET, check, user.auth_verifier)))
          return errorJson("当前主密码校验失败。", 401, "invalid_credentials");

        const nextServerSalt = randomHex(16);
        const nextVerifier = await computeServerVerifier(newAuthHashHex, nextServerSalt);
        const now = Math.floor(Date.now() / 1000);
        const results = await env.SYNC_DB.batch([
          env.SYNC_DB.prepare(`UPDATE users SET kdf_salt = ?, kdf_iterations = ?, server_salt = ?, auth_verifier = ?,
            updated_at = ?, failed_attempts = 0, locked_until = 0 WHERE id = ? AND auth_verifier = ?
            AND EXISTS (SELECT 1 FROM sessions WHERE id = ? AND user_id = ? AND expires_at > ?)`)
            .bind(newKdfSaltHex.toLowerCase(), newKdfIterations, nextServerSalt, nextVerifier, now,
              session.userId, user.auth_verifier, session.sessionId, session.userId, now),
          env.SYNC_DB.prepare(`DELETE FROM sessions WHERE user_id = ? AND id != ?
            AND EXISTS (SELECT 1 FROM users WHERE id = ? AND auth_verifier = ?)`)
            .bind(session.userId, session.sessionId, session.userId, nextVerifier)
        ]);
        if (results[0].meta.changes !== 1) return errorJson("凭据已更改，请重新登录。", 401, "invalid_credentials");
        return json({ ok: true });
      }

      // --- Sync object endpoints ---
      if (path === "/v1/sync/manifest") {
        if (method === "GET") return await getObject(env, session.userId, "sync-v1/manifest.sealed", false);
        if (method === "HEAD") return await getObject(env, session.userId, "sync-v1/manifest.sealed", true);
        if (method === "PUT") {
          const nextRevHeader = request.headers.get("x-stealth-revision");
          const put = await putObject(env, session.userId, "sync-v1/manifest.sealed", request, MAX_META_BYTES);
          if (put.error) return put.error;
          const nextRev = Number(nextRevHeader || "0");
          if (Number.isInteger(nextRev) && nextRev > 0) {
            await env.SYNC_DB.prepare("UPDATE users SET revision = ?, updated_at = ? WHERE id = ?")
              .bind(nextRev, Math.floor(Date.now() / 1000), session.userId)
              .run();
          }
          return json({ ok: true, length: put.length });
        }
      }

      if (path === "/v1/sync/catalog") {
        if (method === "GET") return await getObject(env, session.userId, "sync-v1/catalog.sealed", false);
        if (method === "HEAD") return await getObject(env, session.userId, "sync-v1/catalog.sealed", true);
        if (method === "PUT") {
          const put = await putObject(env, session.userId, "sync-v1/catalog.sealed", request, MAX_META_BYTES);
          if (put.error) return put.error;
          return json({ ok: true, length: put.length });
        }
      }

      if (path.startsWith("/v1/sync/blobs/")) {
        const name = decodeURIComponent(path.slice("/v1/sync/blobs/".length));
        if (!BLOB_NAME_RE.test(name)) return errorJson("非法媒体块名称。", 400);
        const key = "sync-v1/blobs/" + name;
        if (method === "GET") return await getObject(env, session.userId, key, false);
        if (method === "HEAD") return await getObject(env, session.userId, key, true);
        if (method === "PUT") {
          const put = await putObject(env, session.userId, key, request, 0);
          if (put.error) return put.error;
          return json({ ok: true, length: put.length });
        }
        if (method === "DELETE") {
          return await deleteObject(env, session.userId, key);
        }
      }

      return errorJson("接口不存在。", 404, "not_found");
    } catch (err) {
      if (err instanceof BodyTooLarge) return errorJson("请求超过大小限制。", 413, "payload_too_large");
      if (err instanceof SyntaxError) return errorJson("请求格式无效。", 400);
      console.error(JSON.stringify({ event: "worker_error" }));
      return errorJson("云端同步服务内部错误，请稍后重试。", 500, "internal_error");
    }
  },
};
