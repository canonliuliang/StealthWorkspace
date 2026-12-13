// Stealth Cloud Sync Worker — Zero-Knowledge E2EE Sync API (Cloudflare Workers + D1 + optional R2)
// Never receives plaintext master passwords, SyncKeys, bookmarks, or media.

import { accountAPI, accountPage, browserName, browserSignedIn, WEB_LIFETIME } from "./account-web.js";
import { mailPolicy, verifyHuman } from "./account-verification.js";
import { reserveStorage, storageFor } from "./storage-quota.js";
import { adminPortal, adminHost, isAdminOwner } from "./admin-portal.js";

const CHUNK_SIZE = 512 * 1024; // 512 KiB per D1 chunk (safe under D1 row limits)
const MAX_META_BYTES = 16 * 1024 * 1024; // 16 MiB for sealed manifest/catalog
const MAX_D1_BLOB_BYTES = 25 * 1024 * 1024; // 25 MiB per file for D1-only deployments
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

async function issueSession(env, userId, deviceId, deviceName, appVersion, verifier, upgraded = false) {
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
  const protocol = upgraded ? "EXISTS" : "NOT EXISTS";
  const results = await db.batch([
    db.prepare("UPDATE users SET failed_attempts = 0, locked_until = 0, updated_at = ? WHERE id = ? AND auth_verifier = ? AND " + protocol + " (SELECT 1 FROM accounts WHERE user_id=users.id)")
      .bind(now, userId, verifier),
    db.prepare(`DELETE FROM sessions WHERE user_id = ? AND (expires_at <= ? OR (device_id = ? AND device_id != 'unknown'))
                AND EXISTS (SELECT 1 FROM users WHERE id = ? AND auth_verifier = ? AND ${protocol} (SELECT 1 FROM accounts WHERE user_id=users.id))`)
      .bind(userId, now, cleanDeviceId, userId, verifier),
    db.prepare(`INSERT INTO sessions (id, user_id, device_id, device_name, token_hash, expires_at, created_at, last_seen_at, app_version)
                SELECT ?, id, ?, ?, ?, ?, ?, ?, ? FROM users WHERE id = ? AND auth_verifier = ? AND ${protocol} (SELECT 1 FROM accounts WHERE user_id=users.id)`)
      .bind(sessionId, cleanDeviceId, cleanDeviceName, tokenHash, expiresAt, now, now, cleanAppVersion, userId, verifier),
    ...(upgraded ? [db.prepare("INSERT INTO account_sessions(id,vault_access) SELECT id,1 FROM sessions WHERE id=?").bind(sessionId)] : [])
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
    await Promise.resolve(env.SYNC_DB.prepare("UPDATE sessions SET last_seen_at = ?, app_version = ? WHERE id = ?")
      .bind(now, nextVer, row.id)
      .run())
      .catch(() => {});
  }

  return {
    sessionId: row.id,
    userId: row.user_id,
    deviceId: row.device_id,
    deviceName: row.device_name,
    appVersion: row.app_version,
    email: row.email,
    revision: row.revision,
    userUpdatedAt: Number(row.user_updated_at || 0),
  };
}

// D1's meta.changes includes cascading deletes from account_sessions. Only
// count active parent rows returned by this statement, on web and desktop.
async function revokeActiveDevices(db, uid, current, target = null) {
  const now = Math.floor(Date.now()/1000);
  const args = [uid,current,now,current,uid,now];
  if (target !== null) args.push(target);
  const result = await db.prepare(
    "DELETE FROM sessions WHERE user_id=? AND id<>? AND expires_at>? " +
    "AND EXISTS(SELECT 1 FROM sessions WHERE id=? AND user_id=? AND expires_at>?)" +
    (target === null ? "" : " AND id=?") + " RETURNING 1 AS revoked"
  ).bind(...args).all();
  return result.results.length;
}

async function listActiveDevices(env, userId, currentSessionId) {
  const now = Math.floor(Date.now() / 1000);
  const { results } = await env.SYNC_DB.prepare(
    "SELECT id, device_id, device_name, app_version, created_at, last_seen_at, expires_at FROM sessions WHERE user_id = ? AND expires_at > ? " +
    "AND (EXISTS (SELECT 1 FROM accounts WHERE user_id=sessions.user_id) OR NOT EXISTS (SELECT 1 FROM account_sessions WHERE id=sessions.id)) " +
    "ORDER BY last_seen_at DESC, created_at DESC"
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

const storageError = reason => reason==="quota"
  ? errorJson("云空间不足，已保留现有资料。请调整同步范围或联系管理员增加额度。",507,"quota_exceeded")
  : reason==="conflict" ? conflict() : errorJson("同一文件正在更新，请稍后重试。",503,"storage_busy");

async function putObject(env,userId,objectKey,request,maxBytes,verified=null) {
  const db=env.SYNC_DB, now=clockSeconds();
  const bucket=env.SYNC_R2;
  const claimed=request.headers.get("x-stealth-sha256")?.toLowerCase();
  if (bucket && claimed!==undefined && !/^[0-9a-f]{64}$/.test(claimed))
    return {error:errorJson("对象校验值无效。",400,"invalid_checksum")};

  // V2 is already bounded and hashed. Measure V1 ourselves too. For large,
  // length-delimited legacy R2 uploads enforce the declared byte count on the
  // actual stream before R2 can publish it. Never charge only a client hint.
  const declared=Number(request.headers.get("content-length"));
  const streaming=bucket && !maxBytes && request.body && Number.isSafeInteger(declared) &&
    declared>MAX_D1_BLOB_BYTES && typeof FixedLengthStream!=="undefined";
  const bytes=streaming ? null : verified?.data ?? await readLimitedBytes(request,maxBytes || MAX_D1_BLOB_BYTES);
  const length=streaming ? declared : bytes.byteLength;
  const sha=verified?.sha ?? (streaming ? claimed || "" : await sha256Hex(bytes));
  if (bucket && claimed && claimed!==sha)
    return {error:errorJson("传输校验失败。",400,"invalid_checksum")};

  const reserve=()=>reserveStorage(db,userId,objectKey,length,verified?.sha);
  let hold=await reserve();
  if (hold.error==="quota" && verified && await db.prepare(
    "SELECT 1 FROM sync_objects WHERE user_id=? AND object_key LIKE 'sync-v2/%' AND updated_at<? LIMIT 1"
  ).bind(userId,now-86400).first()) {
    // A failed transfer cannot commit a new snapshot to trigger normal GC.
    // Reclaim only expired, unreferenced data under the usual retention rules.
    await retireSnapshots(env,userId,now);
    hold=await reserve();
  }
  if (hold.error) return {error:storageError(hold.error)};
  let uncertain=false;
  try {
    if (bucket) {
      const key="u/"+userId+"/"+objectKey;
      const options=sha ? {sha256:sha} : undefined;
      let stored;
      if (streaming) {
        const stream=new FixedLengthStream(length);
        const controller=new AbortController();
        try {
          [stored]=await Promise.all([
            bucket.put(key,stream.readable,options),
            request.body.pipeTo(stream.writable,{signal:controller.signal})
          ]);
        } finally { controller.abort(); }
      } else stored=await bucket.put(key,bytes,options);
      if (stored?.size!==length) throw new Error("R2 length not confirmed");
      const commit=()=>hold.commit([hold.metadata(sha,0,"r2",now)]);
      try { await commit(); }
      catch {
        // A D1 acknowledgement may have been lost after the R2 write.
        // Never delete a pre-existing backup on an ambiguous response.
        uncertain=true;
        const indexed=await db.prepare(
          "SELECT 1 FROM sync_objects WHERE user_id=? AND object_key=? AND sha256=? AND byte_length=? AND storage_kind='r2'"
        ).bind(userId,objectKey,sha,length).first();
        if (indexed) await hold.cancel();
        else try { await commit(); }
        catch (retryError) {
          // Only newly-created V2 keys without an index can be compensated.
          // Retain the temporary hold if D1 cannot confirm the outcome.
          if (verified && await hold.ownsUnpublishedKey()) {
            await bucket.delete(key);
            uncertain=false;
          }
          throw retryError;
        }
      }
    } else await storeChunks(db,userId,objectKey,bytes,sha,now,hold);
    return {length,sha};
  } catch (err) {
    if (!uncertain) await hold.cancel();
    throw err;
  }
}

async function storeChunks(db,userId,objectKey,bytes,sha,now,hold) {
  const chunkCount = Math.max(1, Math.ceil(bytes.byteLength / CHUNK_SIZE));
  const metadata = hold.metadata(sha,chunkCount,"d1",now);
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
    await hold.commit([removeOld, metadata, ...chunks(objectKey, 0)]);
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
      await hold.commit([removeOld, metadata,
        db.prepare("UPDATE sync_chunks SET object_key = ? WHERE user_id = ? AND object_key = ?").bind(objectKey, userId, stage),
        releaseStage]);
    } catch (err) {
      // Cascading deletion releases partial chunks. Interrupted cleanup is
      // recovered on the next staged upload for this user.
      try { await releaseStage.run(); } catch { /* Retry on the next staged upload. */ }
      throw err;
    }
  }
}

async function getObject(env, userId, objectKey, headOnly = false) {
  const meta = await env.SYNC_DB.prepare(
    "SELECT byte_length, sha256, chunk_count, storage_kind FROM sync_objects WHERE user_id = ? AND object_key = ?"
  )
    .bind(userId, objectKey)
    .first();

  if (!meta) {
    // Also probe R2 directly if bound
    if (env.SYNC_R2 && objectKey.startsWith("sync-v1/")) {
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

async function deleteObject(env,userId,objectKey) {
  const db=env.SYNC_DB;
  const hold=await reserveStorage(db,userId,objectKey,0);
  if (hold.error) return storageError(hold.error);
  try {
    const meta=await db.prepare("SELECT storage_kind FROM sync_objects WHERE user_id=? AND object_key=?")
      .bind(userId,objectKey).first();
    if (meta?.storage_kind==="r2" && !env.SYNC_R2) throw new Error("R2 unavailable");
    if (env.SYNC_R2) await env.SYNC_R2.delete("u/"+userId+"/"+objectKey);
    await hold.commit([db.prepare("DELETE FROM sync_objects WHERE user_id=? AND object_key=?").bind(userId,objectKey)]);
    return new Response(null,{status:204});
  } catch {
    await hold.cancel();
    return errorJson("对象删除尚未完成，请重试。",503,"storage_unavailable");
  }
}


// V2: mailbox verification establishes an account session. A separate vault
// proof is required even with a valid email session. No test login route.
const PART_BYTES = 8 * 1024 * 1024;
const clockSeconds = () => Math.floor(Date.now() / 1000);
const codeError = () => errorJson("验证码无效或已过期，请重新获取。", 400, "invalid_code");
const throttled = () => errorJson("请求过于频繁，请稍后重试。", 429, "rate_limited");
const conflict = () => errorJson("其他设备已提交更新，请重新同步。", 409, "revision_changed");
const proofError = () => errorJson("保险箱验证失败，请核对原主密码。", 403, "vault_proof");
const privateDigest = async (env, s) => bytesToHex(await hmacSha256(env.TOKEN_SECRET, "account-v2/" + s));

async function sendCode(env, email, code, id) {
  const message = { from: env.MAIL_FROM, to: email, subject: "Stealth 登录验证码",
    text: "你的 Stealth 登录验证码是 " + code + "。5 分钟内有效，请勿转发。若未申请，请忽略这封邮件。",
    html: '<div style="font:16px system-ui"><b>Stealth</b><p>登录验证码</p><strong style="font-size:30px;letter-spacing:5px">' +
      code + "</strong><p>5 分钟内有效，请勿转发。若未申请，请忽略这封邮件。</p></div>" };
  if (typeof env.EMAIL?.send === "function") return await env.EMAIL.send(message);
  const sent = await fetch("https://api.resend.com/emails", {
    method: "POST", redirect: "error", signal: AbortSignal.timeout(10000),
    headers: { "content-type": "application/json", "authorization": "Bearer " + env.RESEND_API_KEY, "idempotency-key": id },
    body: JSON.stringify(message)
  });
  await sent.body?.cancel();
  if (!sent.ok) throw new Error("Delivery unavailable");
}

async function consumeLimit(db, scope, now, period, max) {
  const window = Math.floor(now / period) * period;
  const limit = await db.prepare(
    "INSERT INTO send_limits(scope,window,used) VALUES (?,?,1) ON CONFLICT(scope) DO UPDATE SET " +
    "used=CASE WHEN window=excluded.window THEN used+1 ELSE 1 END,window=excluded.window WHERE window<>excluded.window OR used<?"
  ).bind(scope, window, max).run();
  return limit.meta.changes === 1;
}

async function startEmail(request, env, web = false) {
  const failure = () => errorJson("邮件服务暂不可用，请稍后再试。", 503, "mail_unavailable");
  const policy = mailPolicy(env);
  if (!policy.ready) return failure();
  const db = env.SYNC_DB;
  const body = await readJson(request, policy.required ? 4096 : 1024);
  const email = normalizeEmail(body?.email);
  if (!email || !/^[^\s<>,;:@]+@[a-z0-9.-]+\.[a-z0-9-]+$/.test(email) || /[\x00-\x1f\x7f]/.test(email))
    return errorJson("请输入有效邮箱。");
  if (policy.required) {
    try {
      if (!await verifyHuman(request, env, body.verification, web, readJson))
        return errorJson("请重新完成人机验证。旧版客户端请先升级。", 403, "check_required");
    } catch {
      return errorJson("人机验证暂时不可用，请稍后重试。", 503, "check_unavailable");
    }
  }
  const now = clockSeconds();
  const ip = await privateDigest(env, "ip/" + (request.headers.get("cf-connecting-ip") || "local"));
  const key = await privateDigest(env, "email/" + email);
  if (!await consumeLimit(db, ip, now, 900, 12)) return throttled();
  const id = crypto.randomUUID();
  let n;
  do { n = crypto.getRandomValues(new Uint32Array(1))[0]; } while (n >= 4294000000);
  const code = String(n % 1000000).padStart(6, "0");
  const proof = await privateDigest(env, (web ? "web/" : "") + id + "/" + key + "/" + code);
  // Reserve the resend slot without replacing an already delivered code. A rejected
  // request or a provider outage must not invalidate the last usable challenge.
  const day = Math.floor(now / 86400) * 86400, budget = "account-mail-day";
  const inserted = await db.prepare(
    "INSERT INTO email_challenges(email_key,id,proof,expires,resend) " +
    "SELECT ?,?,'',?,? WHERE NOT EXISTS (SELECT 1 FROM send_limits WHERE window=? AND " +
    "((scope=? AND used>=10) OR (scope=? AND used>=?))) " +
    "ON CONFLICT(email_key) DO UPDATE SET resend=excluded.resend WHERE resend<=?"
  ).bind(key, id, now + 60, now + 60, day, key, budget, policy.daily, now).run();
  if (inserted.meta.changes !== 1 || !await consumeLimit(db, key, now, 86400, 10) ||
      !await consumeLimit(db, budget, now, 86400, policy.daily)) return throttled();
  try { await sendCode(env, email, code, id); }
  catch {
    await db.prepare("DELETE FROM email_challenges WHERE id=?").bind(id).run();
    return failure();
  }
  const [published] = await db.batch([
    db.prepare("UPDATE email_challenges SET id=?,proof=?,expires=?,attempts=0,delivered=1 WHERE email_key=? AND resend=?")
      .bind(id, proof, now + 300, key, now + 60),
    db.prepare("DELETE FROM email_challenges WHERE expires<=? AND resend<=?").bind(now, now),
    db.prepare("DELETE FROM send_limits WHERE window<?").bind(now - 172800)
  ]);
  if (published.meta.changes !== 1) return failure();
  return json({ challengeId: id, resendSeconds: 60, expiresSeconds: 300 }, 202);
}

function accountEvent(db, user, device, type, now) {
  return [
    db.prepare("INSERT INTO account_events VALUES(?,?,?,?,?)").bind(crypto.randomUUID(), user, device, type, now),
    db.prepare("DELETE FROM account_events WHERE user_id=? AND id NOT IN (SELECT id FROM account_events WHERE user_id=? ORDER BY happened_at DESC,rowid DESC LIMIT 20)").bind(user,user)
  ];
}

async function verifyEmail(request, env, web = false) {
  const db = env.SYNC_DB, now = clockSeconds(), body = await readJson(request, 4096);
  const email = normalizeEmail(body?.email), id = body?.challengeId, code = body?.code;
  if (!email || typeof id !== "string" || !SESSION_ID_RE.test(id) || typeof code !== "string" || !/^\d{6}$/.test(code))
    return codeError();
  const key = await privateDigest(env, "email/" + email);
  const proof = await privateDigest(env, (web ? "web/" : "") + id + "/" + key + "/" + code);
  // Both statements run in a single D1 transaction. Even simultaneous requests
  // cannot consume a code twice, nor succeed after five incorrect attempts.
  const checked = await db.batch([
    db.prepare("UPDATE email_challenges SET attempts=attempts+1 WHERE id=? AND email_key=? AND expires>? AND delivered=1 AND attempts<5 AND proof<>?")
      .bind(id, key, now, proof),
    db.prepare("UPDATE email_challenges SET delivered=0,proof='',expires=resend WHERE id=? AND email_key=? AND expires>? AND delivered=1 AND attempts<5 AND proof=?")
      .bind(id, key, now, proof)
  ]);
  if (checked[1].meta.changes !== 1) return codeError();
  const newId = crypto.randomUUID();
  await db.batch([
    db.prepare("INSERT OR IGNORE INTO users(id,email,kdf_salt,kdf_iterations,server_salt,auth_verifier,created_at,updated_at) VALUES (?,?,?,600000,?,?,?,?)")
      .bind(newId, email, randomHex(16), randomHex(16), randomHex(32), now, now),
    db.prepare("INSERT INTO accounts(user_id,verified_at) SELECT id,? FROM users WHERE id=?").bind(now, newId)
  ]);
  const u = await db.prepare("SELECT u.id,u.kdf_salt,u.kdf_iterations,u.revision,a.bound FROM users u LEFT JOIN accounts a ON a.user_id=u.id WHERE u.email=?").bind(email).first();
  const legacy = u.bound === null, bound = legacy || !!u.bound;
  if (web && legacy) return errorJson("请先在桌面版 Stealth 中验证原保险箱，完成旧账号升级。",403,"legacy");
  const expires = now + (web ? WEB_LIFETIME : legacy ? 600 : SESSION_TTL_SECONDS);
  const sid = crypto.randomUUID(), payload = [sid, u.id, expires, randomHex(24)].join(".");
  // A web cookie is opaque to the desktop bearer-token parser and never grants vault access.
  const token = web ? "web." + sid + "." + randomHex(32) :
    payload + "." + bytesToHex(await hmacSha256(env.TOKEN_SECRET, payload));
  const hash = await sha256Hex(new TextEncoder().encode(token));
  const device = web ? browserName(request) : (typeof body.deviceName === "string" ? body.deviceName : "Windows").replace(/[\p{C}]/gu, "").trim().slice(0, 64) || "Windows";
  const did = !web && typeof body.deviceId === "string" && SESSION_ID_RE.test(body.deviceId) ? body.deviceId : crypto.randomUUID();
  const ver = web ? "Web" : sanitizeAppVersion(body.appVersion);
  await db.batch([
    db.prepare("DELETE FROM sessions WHERE user_id=? AND (expires_at<=? OR (device_id=? AND id IN (SELECT id FROM account_sessions)))")
      .bind(u.id,now,did),
    db.prepare("INSERT INTO sessions(id,user_id,device_id,device_name,token_hash,expires_at,created_at,last_seen_at,app_version) VALUES (?,?,?,?,?,?,?,?,?)")
      .bind(sid,u.id,did,device,hash,expires,now,now,ver),
    db.prepare("INSERT INTO account_sessions(id) VALUES(?)").bind(sid),
    ...(legacy ? [] : accountEvent(db,u.id,device,"login",now))
  ]);
  if (web) return browserSignedIn(token);
  return json({ userId: u.id, email, sessionId: sid, accessToken: token,
    expiresAtUtc: new Date(expires*1000).toISOString(), needsMigration: legacy,
    bound, revision: u.revision, kdfSaltHex: bound ? u.kdf_salt : "", kdfIterations: bound ? u.kdf_iterations : 0 });
}

async function verifyVaultProof(env, u, proof) {
  if (typeof proof !== "string" || !/^[0-9a-f]{64}$/i.test(proof)) return proofError();
  if (!await reserveAuthAttempt(env.SYNC_DB, u.id, u.auth_verifier, clockSeconds())) return throttled();
  const candidate = await computeServerVerifier(proof,u.server_salt);
  return await timingSafeHexEqual(env.TOKEN_SECRET,candidate,u.auth_verifier) ? null : proofError();
}

function validVault(v) {
  return typeof v?.authHashHex === "string" && typeof v.kdfSaltHex === "string" &&
    /^[0-9a-f]{64}$/i.test(v.authHashHex) && /^[0-9a-f]{32}$/i.test(v.kdfSaltHex) &&
    Number.isInteger(v.kdfIterations) && v.kdfIterations >= 100000 && v.kdfIterations <= 2000000;
}

async function vaultAccess(request, env, session, account) {
  const db = env.SYNC_DB, now = clockSeconds(), input = await readJson(request,4096);
  if (!validVault(input)) return proofError();
  const uid = session.userId, sid = session.sessionId;
  const user = await db.prepare("SELECT * FROM users WHERE id=?").bind(uid).first();
  const legacy = account.bound === null;
  if (legacy || account.bound) {
    const error = await verifyVaultProof(env,user,input.authHashHex);
    if (error) return error;
    if (user.kdf_salt.toLowerCase() !== input.kdfSaltHex.toLowerCase() || user.kdf_iterations !== input.kdfIterations) return proofError();
  } else if (input.bind !== true) return proofError();
  const salt = randomHex(16);
  const verifier = legacy || account.bound ? user.auth_verifier : await computeServerVerifier(input.authHashHex,salt);
  const authorized = "EXISTS (SELECT 1 FROM sessions WHERE id=? AND user_id=? AND expires_at>?)";
  const ops = [];
  if (legacy) {
    ops.push(db.prepare("INSERT INTO accounts(user_id,verified_at,bound) SELECT id,?,1 FROM users WHERE id=? AND auth_verifier=? AND " + authorized)
      .bind(now,uid,user.auth_verifier,sid,uid,now),
      db.prepare("DELETE FROM sessions WHERE user_id=? AND id<>? AND EXISTS(SELECT 1 FROM accounts WHERE user_id=?)").bind(uid,sid,uid));
  }
  if (!legacy && !account.bound) {
    ops.push(db.prepare("UPDATE users SET kdf_salt=?,kdf_iterations=?,server_salt=?,auth_verifier=? WHERE id=? AND auth_verifier=? AND " + authorized)
      .bind(input.kdfSaltHex.toLowerCase(),input.kdfIterations,salt,verifier,uid,user.auth_verifier,sid,uid,now),
      db.prepare("UPDATE accounts SET bound=1 WHERE user_id=? AND EXISTS(SELECT 1 FROM users WHERE id=? AND auth_verifier=?)").bind(uid,uid,verifier));
  }
  ops.push(db.prepare("UPDATE users SET failed_attempts=0, locked_until=0 WHERE id=? AND auth_verifier=?").bind(uid,verifier),
    db.prepare("UPDATE account_sessions SET vault_access=1 WHERE id=? AND EXISTS(SELECT 1 FROM users u JOIN accounts a ON u.id=a.user_id WHERE u.id=? AND u.auth_verifier=? AND a.bound=1) AND "+authorized)
      .bind(sid,uid,verifier,sid,uid,now));
  const result = await db.batch(ops);
  if (result.at(-1).meta.changes !== 1) return conflict();
  if (legacy) {
    // Reissue a normal session after the short-lived migration challenge.
    const issued = await issueSession(env,uid,session.deviceId,session.deviceName,session.appVersion,verifier,true);
    if (!issued) return conflict();
    await audit(env,session,"migrated");
    return json({ok:true,accessToken:issued.token,sessionId:issued.sessionId,expiresAtUtc:issued.expiresAtUtc});
  }
  if (!account.bound) await audit(env,session,"bind");
  return json({ok:true});
}

// Account activity cannot turn a successful change into a failed response.
async function audit(env,session,type) {
  try {
    await env.SYNC_DB.batch(accountEvent(env.SYNC_DB,session.userId,session.deviceName,type,clockSeconds()));
  } catch { console.warn("account event unavailable"); }
}

// Immutable ciphertext parts and an atomic, revision-checked snapshot pointer.
// A missing R2 binding must never look like a new, empty vault.
async function writeImmutable(env, uid, key, request, limit, expected = null) {
  const data = await readLimitedBytes(request,limit);
  if (!data.length) return errorJson("密文为空。");
  const sha = await sha256Hex(data);
  if (expected && sha !== expected) return errorJson("传输校验失败。",400,"invalid_checksum");
  const exists = await env.SYNC_DB.prepare("SELECT sha256,storage_kind FROM sync_objects WHERE user_id=? AND object_key=?").bind(uid,key).first();
  if (exists) {
    if (exists.sha256 !== sha || exists.storage_kind==="retiring") return conflict();
    if (exists.storage_kind!=="r2") return json({ok:true});
    if (!env.SYNC_R2) return errorJson("对象存储不可用。",503);
    if (await env.SYNC_R2.head("u/"+uid+"/"+key)) return json({ok:true});
    // A previously stored, independently verified digest allows repairing missing bytes.
  }
  const result = await putObject(env,uid,key,request,limit,{data,sha});
  return result.error || json({ok:true});
}

// An encrypted manifest is opaque to the Worker. The client additionally supplies
// an unordered set of ciphertext digests so commits can verify object availability
// and garbage collection never has to guess which parts remain in use.
async function indexParts(request,env,s) {
  const {stage,parts} = await readJson(request,32768) || {};
  if (typeof stage!=="string" || !SESSION_ID_RE.test(stage) || !Array.isArray(parts) ||
      parts.length===0 || parts.length>384 || parts.some(h=>typeof h!=="string" || !/^[0-9a-f]{64}$/.test(h)))
    return errorJson("分段索引无效。");
  const db=env.SYNC_DB;
  const values=JSON.stringify([...new Set(parts)]);
  await db.prepare(
    "INSERT OR IGNORE INTO snapshot_parts(user_id,snapshot,object_key) " +
    "SELECT o.user_id,t.id,o.object_key FROM snapshot_stages t JOIN json_each(?) j " +
    "JOIN sync_objects o ON o.user_id=t.user_id AND o.object_key='sync-v2/parts/'||j.value AND o.sha256=j.value " +
    "WHERE t.id=? AND t.user_id=? AND t.session_id=? AND t.base_revision=? AND o.storage_kind IN ('d1',?)"
  ).bind(values,stage,s.userId,s.sessionId,s.revision,env.SYNC_R2?"r2":"d1").run();
  const missing=await db.prepare(
    "SELECT 1 FROM json_each(?) j WHERE NOT EXISTS(SELECT 1 FROM snapshot_parts p WHERE p.user_id=? AND p.snapshot=? AND p.object_key='sync-v2/parts/'||j.value)"
  ).bind(values,s.userId,stage).first();
  return missing ? errorJson("云端分段缺失，请重新同步。",409,"missing_part") : json({ok:true});
}

async function retireSnapshots(env,uid,now) {
  const db=env.SYNC_DB, cutoff=now-86400;
  // Do not touch legacy objects. A V1 catalog can still be needed after migration.
  await db.batch([
    db.prepare("DELETE FROM storage_reservations WHERE user_id=? AND expires_at<=unixepoch()").bind(uid),
    db.prepare("DELETE FROM snapshot_stages WHERE user_id=? AND started_at<?").bind(uid,cutoff),
    db.prepare("DELETE FROM snapshot_parts WHERE user_id=? AND NOT EXISTS(" +
      "SELECT 1 FROM accounts a WHERE a.user_id=? AND (a.snapshot=snapshot_parts.snapshot OR a.previous_snapshot=snapshot_parts.snapshot)) " +
      "AND NOT EXISTS(SELECT 1 FROM snapshot_stages t WHERE t.id=snapshot_parts.snapshot AND t.user_id=?)").bind(uid,uid,uid)
  ]);
  const unused = "NOT EXISTS(SELECT 1 FROM storage_reservations r WHERE r.user_id=sync_objects.user_id AND r.object_key=sync_objects.object_key AND r.expires_at>unixepoch()) " +
    "AND NOT EXISTS(SELECT 1 FROM snapshot_parts p WHERE p.user_id=sync_objects.user_id AND p.object_key=sync_objects.object_key) " +
    "AND NOT EXISTS(SELECT 1 FROM accounts a WHERE a.user_id=sync_objects.user_id AND substr(sync_objects.object_key,9,36) IN (a.snapshot,a.previous_snapshot)) " +
    "AND NOT EXISTS(SELECT 1 FROM snapshot_stages t WHERE t.user_id=sync_objects.user_id AND t.id=substr(sync_objects.object_key,9,36))";
  const {results}=await db.prepare(
    "SELECT object_key,storage_kind FROM sync_objects WHERE user_id=? AND updated_at<? AND object_key LIKE 'sync-v2/%' AND " +
    unused+" ORDER BY updated_at LIMIT 12"
  ).bind(uid,cutoff).all();
  for (const o of results) {
    if (o.storage_kind==="d1") {
      // Both the owner test and deletion execute in one statement. The FK removes the chunks.
      await db.prepare("DELETE FROM sync_objects WHERE user_id=? AND object_key=? AND updated_at<? AND storage_kind='d1' AND "+unused)
        .bind(uid,o.object_key,cutoff).run();
    } else if (env.SYNC_R2 && ["r2","retiring"].includes(o.storage_kind)) {
      const claim=await db.prepare("UPDATE sync_objects SET storage_kind='retiring',updated_at=? WHERE user_id=? AND object_key=? " +
        "AND updated_at<? AND storage_kind IN ('r2','retiring') AND "+unused).bind(now,uid,o.object_key,cutoff).run();
      if (!claim.meta.changes) continue;
      // If object deletion fails the tombstone survives; a future pass can retry.
      await env.SYNC_R2.delete("u/"+uid+"/"+o.object_key);
      await db.prepare("DELETE FROM sync_objects WHERE user_id=? AND object_key=? AND storage_kind='retiring' AND updated_at=?")
        .bind(uid,o.object_key,now).run();
    }
  }
}

async function commitSnapshot(request,env,s,ctx) {
  const db = env.SYNC_DB, now = clockSeconds();
  const body = await readJson(request,4096), base = body?.baseRevision, stage = body?.stage;
  if (typeof stage!=="string" || !Number.isSafeInteger(body?.partCount) || body.partCount<0) return conflict();
  if (!SESSION_ID_RE.test(stage) || !Number.isSafeInteger(base) || base < 0 || base !== s.revision || body.revision !== base+1) return conflict();
  const u = await db.prepare("SELECT * FROM users WHERE id=?").bind(s.userId).first();
  let salt=u.server_salt, verifier=u.auth_verifier, kdf=u.kdf_salt, iterations=u.kdf_iterations;
  const rotate = body.rotate;
  if (rotate) {
    if (!validVault(rotate)) return proofError();
    const denied = await verifyVaultProof(env,u,rotate.currentAuthHashHex);
    if (denied) return denied;
    salt = randomHex(16);
    verifier = await computeServerVerifier(rotate.authHashHex,salt);
    kdf = rotate.kdfSaltHex.toLowerCase();
    iterations = rotate.kdfIterations;
  }
  const prefix = "sync-v2/" + stage + "/";
  const ops = [
    db.prepare("UPDATE accounts SET previous_snapshot=snapshot,snapshot=? WHERE user_id=? AND bound=1 " +
      "AND EXISTS(SELECT 1 FROM snapshot_stages t JOIN users u ON u.id=t.user_id JOIN sessions s ON s.id=t.session_id AND s.user_id=u.id " +
      "WHERE t.id=? AND u.id=? AND u.revision=? AND u.auth_verifier=? AND t.base_revision=u.revision AND s.id=? AND s.expires_at>?) " +
      "AND (SELECT count(*) FROM sync_objects WHERE user_id=? AND object_key IN (?,?) AND storage_kind IN ('d1',?))=2 " +
      "AND (SELECT count(*) FROM snapshot_parts WHERE user_id=? AND snapshot=?)=? " +
      "AND NOT EXISTS(SELECT 1 FROM snapshot_parts p LEFT JOIN sync_objects o ON p.user_id=o.user_id AND p.object_key=o.object_key " +
      "WHERE p.user_id=? AND p.snapshot=? AND (o.storage_kind IS NULL OR o.storage_kind NOT IN ('d1',?)))")
      .bind(stage,s.userId,stage,s.userId,base,u.auth_verifier,s.sessionId,now,s.userId,prefix+"catalog",prefix+"manifest",env.SYNC_R2?"r2":"d1",
        s.userId,stage,body.partCount,s.userId,stage,env.SYNC_R2?"r2":"d1"),
    db.prepare("UPDATE users SET revision=?,updated_at=?,kdf_salt=?,kdf_iterations=?,server_salt=?,auth_verifier=?,failed_attempts=0,locked_until=0 " +
      "WHERE id=? AND revision=? AND EXISTS(SELECT 1 FROM accounts WHERE user_id=? AND snapshot=?)")
      .bind(base+1,now,kdf,iterations,salt,verifier,s.userId,base,s.userId,stage)
  ];
  if (rotate) ops.push(db.prepare("DELETE FROM sessions WHERE user_id=? AND id<>? AND EXISTS(SELECT 1 FROM users WHERE id=? AND auth_verifier=?)")
    .bind(s.userId,s.sessionId,s.userId,verifier));
  ops.push(db.prepare("DELETE FROM snapshot_stages WHERE user_id=? AND id=? AND session_id=? " +
    "AND EXISTS(SELECT 1 FROM accounts WHERE user_id=? AND snapshot=?)").bind(s.userId,stage,s.sessionId,s.userId,stage));
  const results = await db.batch(ops);
  if (!results[0].meta.changes || !results[1].meta.changes) return conflict();
  const maintenance=retireSnapshots(env,s.userId,now).catch(()=>console.warn("snapshot cleanup deferred"));
  if (ctx?.waitUntil) ctx.waitUntil(maintenance); else await maintenance;
  if (rotate) await audit(env,s,"rotate");
  return json({ok:true,revision:base+1});
}

async function syncV2(request,env,s,a,path,ctx) {
  const method = request.method, uid = s.userId, db = env.SYNC_DB;
  const read = method==="GET" || method==="HEAD";
  if (!a.vault_access) return proofError();
  if (path === "/v2/sync/commit" && method === "POST") return commitSnapshot(request,env,s,ctx);
  if (path === "/v2/sync/index" && method === "POST") return indexParts(request,env,s);
  const part = /^\/v2\/sync\/parts\/([0-9a-f]{64})$/.exec(path);
  if (part) {
    const key = "sync-v2/parts/" + part[1];
    if (read) return getObject(env,uid,key,method==="HEAD");
    if (method==="PUT") return writeImmutable(env,uid,key,request,PART_BYTES,part[1]);
  }
  // Old D1 media remains readable after attaching an R2 bucket.
  const old = /^\/v2\/sync\/blobs\/([A-Za-z0-9._-]{1,128}\.svault)$/i.exec(path);
  if (read && old) return getObject(env,uid,"sync-v1/blobs/"+old[1],method==="HEAD");
  const type = /^\/v2\/sync\/(catalog|manifest)$/.exec(path)?.[1];
  if (!type) return errorJson("接口不存在。",404);
  if (read) {
    const key = a.snapshot ? "sync-v2/"+a.snapshot+"/"+type : "sync-v1/"+type+".sealed";
    const reply = await getObject(env,uid,key,method==="HEAD");
    if (reply.status===404 && (a.snapshot || s.revision>0)) return errorJson("快照缺失。",503,"storage_inconsistent");
    reply.headers.set("x-stealth-revision",String(s.revision));
    return reply;
  }
  if (method!=="PUT") return errorJson("不支持的操作。",405);
  if (!request.headers.has("x-stealth-base-revision")) return conflict();
  const base = Number(request.headers.get("x-stealth-base-revision"));
  if (base !== s.revision) return conflict();
  let stage = request.headers.get("x-stealth-stage");
  if (type==="catalog") {
    stage = crypto.randomUUID();
    await db.prepare("INSERT INTO snapshot_stages VALUES(?,?,?,?,?)").bind(stage,uid,s.sessionId,base,clockSeconds()).run();
  } else if (!SESSION_ID_RE.test(stage || "") || !await db.prepare(
     "SELECT 1 FROM snapshot_stages WHERE id=? AND user_id=? AND session_id=? AND base_revision=?")
     .bind(stage,uid,s.sessionId,base).first()) return conflict();
  let reply;
  try {
    reply=await writeImmutable(env,uid,"sync-v2/"+stage+"/"+type,request,MAX_META_BYTES);
    if (reply.ok) reply.headers.set("x-stealth-stage",stage);
    return reply;
  } finally {
    if (type==="catalog" && !reply?.ok)
      await db.prepare("DELETE FROM snapshot_stages WHERE id=? AND user_id=?").bind(stage,uid).run();
  }
}

async function dispatchAccount(request,env,session,path,account,ctx) {
  const db=env.SYNC_DB, uid=session.userId;
  if (path==="/v2/vaults/access" && request.method==="POST")
    return vaultAccess(request,env,session,account);
  if (path==="/v2/auth/logout" && request.method==="POST") {
    const out=await db.prepare("DELETE FROM sessions WHERE id=?").bind(session.sessionId).run();
    if (account.bound!==null && out.meta.changes===1) await audit(env,session,"logout");
    return json({ok:true});
  }
  if (account.bound===null) return proofError();
  if (path.startsWith("/v2/sync/")) return syncV2(request,env,session,account,path,ctx);
  if (path==="/v2/devices/current" && request.method==="PATCH") {
    const name = (await readJson(request,1024))?.deviceName;
    if (typeof name !== "string" || !name.trim() || name.length>64 || /[\p{C}]/u.test(name)) return errorJson("设备名称无效。");
    const renamed=await db.prepare("UPDATE sessions SET device_name=? WHERE id=? AND user_id=?").bind(name.trim(),session.sessionId,uid).run();
    if (!renamed.meta.changes) return errorJson("请重新登录。",401);
    await audit(env,{...session,deviceName:name.trim()},"rename");
    return json({ok:true});
  }
  if (path==="/v2/devices" && request.method==="GET") return "/v1/sync/overview";
  if (path.startsWith("/v2/devices/") && (request.method==="DELETE" || (path==="/v2/devices/revoke-others" && request.method==="POST")))
    return path.replace("/v2/devices/","/v1/auth/sessions/");
  return errorJson("接口不存在。",404);
}

export default {
  async fetch(request, env, ctx) {
    try {
      const url = new URL(request.url);
      let path = url.pathname;
      const method = request.method.toUpperCase();

      // Do not fall through to signup, user sessions, vault, release or
      // sync routes on the isolated management origin, even on a bad path.
      if (url.hostname.replace(/\.$/,"")===adminHost) return await adminPortal(request,env,url,{
        readJson, privateDigest, verifyHmacHex, randomHex, consumeLimit
      });
      if (path==="/admin" || path.startsWith("/admin/") || path.startsWith("/account/admin.") ||
          path.startsWith("/auth/") || path.startsWith("/account/api/admin/")) return errorJson("接口不存在。",404,"not_found");
      const page = await accountPage(request, path, env, sha256Hex);
      if (page) return page;
      if (path.startsWith("/account/api/")) return await accountAPI(request, env, url, {
        readJson, sha256Hex, startEmail, verifyEmail, listActiveDevices, revokeActiveDevices, audit
      });

      if (path === "/health" && method === "GET") {
        const mail = mailPolicy(env);
        return json({
          ok: true,
          service: "stealth-cloud-sync",
          version: 5,
          accountProtocol: 2,
          emailLogin: mail.ready,
          emailTest: mail.test,
          humanVerification: mail.required,
          partBytes: PART_BYTES,
          storage: env.SYNC_R2 ? "r2" : "d1",
          maxBlobBytes: env.SYNC_R2 ? 0 : MAX_D1_BLOB_BYTES,
          updatesFeed: true,
          updatesProxy: true,
          deviceManagement: true,
        }, 200, {vary:"Accept, Sec-Fetch-Dest"});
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

      if (path === "/v2/auth/code" && method === "POST") return await startEmail(request,env);
      if (path === "/v2/auth/verify" && method === "POST") return await verifyEmail(request,env);
      // --- Legacy auth endpoints ---
      if (path === "/v1/auth/kdf" && method === "POST") {
        const body = await readJson(request);
        const email = normalizeEmail(body?.email);
        if (!email) return errorJson("请输入有效的邮箱地址。", 400);

        const user = await env.SYNC_DB.prepare("SELECT kdf_salt, kdf_iterations FROM users WHERE email = ? AND NOT EXISTS (SELECT 1 FROM accounts WHERE user_id=users.id)")
          .bind(email)
          .first();
        if (user) {
          return json({ ok: true, kdfSaltHex: user.kdf_salt, kdfIterations: user.kdf_iterations });
        }
        // Anti-enumeration deterministic salt for non-existent emails
        const fake = await hmacSha256(env.TOKEN_SECRET, "fake-kdf-salt:" + email);
        return json({ ok: true, kdfSaltHex: bytesToHex(fake.subarray(0, 16)), kdfIterations: 600000 });
      }

      // Keep legacy sign-in for migration, never permit a new unverified claim
      // on an address, even when the mail provider is temporarily unavailable.
      if (path === "/v1/auth/register" && method === "POST")
        return errorJson("请升级 Stealth 并使用验证码登录。",426,"upgrade_required");

      if (path === "/v1/auth/login" && method === "POST") {
        const body = await readJson(request);
        const email = normalizeEmail(body?.email);
        const authHashHex = typeof body?.authHashHex === "string" ? body.authHashHex.trim() : "";
        if (!email || authHashHex.length !== 64 || !HEX_RE.test(authHashHex))
          return errorJson("邮箱或主密码不正确。", 401, "invalid_credentials");

        const user = await env.SYNC_DB.prepare(
          "SELECT id, email, server_salt, auth_verifier, failed_attempts, locked_until FROM users WHERE email = ? AND NOT EXISTS (SELECT 1 FROM accounts WHERE user_id=users.id)"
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

      const account = await env.SYNC_DB.prepare(
        "SELECT a.bound,a.snapshot,c.vault_access FROM account_sessions c LEFT JOIN accounts a ON a.user_id=? WHERE c.id=?"
      ).bind(session.userId,session.sessionId).first();
      if (path.startsWith("/v2/")) {
        if (!account) return errorJson("请重新登录。",401,"unauthorized");
        const next = await dispatchAccount(request,env,session,path,account,ctx);
        if (typeof next !== "string") return next;
        path = next;
      } else if (account || await env.SYNC_DB.prepare("SELECT 1 FROM accounts WHERE user_id=?").bind(session.userId).first()) {
        return errorJson("请在新版 Stealth 中登录。",401,"unauthorized");
      }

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
        const revokedCount = await revokeActiveDevices(env.SYNC_DB,session.userId,session.sessionId);
        if (account && revokedCount) await audit(env,session,"revoke_others");
        return json({ ok: true, revokedCount });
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
        if (account) await audit(env,session,"revoke");
        return json({ ok: true, revokedSessionId: targetId, revokedCurrent: targetId === session.sessionId });
      }

      if (path === "/v1/sync/overview" && method === "GET") {
        const stats = await env.SYNC_DB.prepare(
          `SELECT
             COUNT(*) AS object_count,
             COALESCE(SUM(byte_length), 0) AS total_bytes,
             COALESCE(SUM(CASE WHEN object_key LIKE 'sync-v1/blobs/%' OR object_key LIKE 'sync-v2/parts/%' THEN 1 ELSE 0 END), 0) AS blob_count,
             COALESCE(SUM(CASE WHEN object_key LIKE 'sync-v1/blobs/%' OR object_key LIKE 'sync-v2/parts/%' THEN byte_length ELSE 0 END), 0) AS blob_bytes,
             COALESCE(SUM(CASE WHEN object_key NOT LIKE 'sync-v1/blobs/%' AND object_key NOT LIKE 'sync-v2/parts/%' THEN byte_length ELSE 0 END), 0) AS meta_bytes,
             COALESCE(MAX(updated_at), 0) AS last_object_updated_at
           FROM sync_objects
           WHERE user_id = ? AND storage_kind <> 'staging'`
        )
          .bind(session.userId)
          .first();
        const devices = await listActiveDevices(env, session.userId, session.sessionId);
        const events = account ? (await env.SYNC_DB.prepare(
          "SELECT device,kind,happened_at AS happenedAt FROM account_events WHERE user_id=? ORDER BY happened_at DESC,rowid DESC LIMIT 20"
        ).bind(session.userId).all()).results : [];
        const lastUpdatedSec = Math.max(Number(stats?.last_object_updated_at || 0), session.userUpdatedAt || 0);
        // The desktop opens a separate site, without a session or credentials.
        const showAdmin=account && await isAdminOwner(env,session.userId);
        return json({
          ok: true,
          ...(showAdmin ? {admin:true} : {}),
          userId: session.userId,
          email: session.email,
          revision: Number(session.revision || 0),
          storage: env.SYNC_R2 ? "r2" : "d1",
          maxBlobBytes: env.SYNC_R2 ? 0 : MAX_D1_BLOB_BYTES,
          usage: {
            totalBytes: Number(stats?.total_bytes || 0),
            limitBytes: (await storageFor(env.SYNC_DB,session.userId)).limitBytes,
            objectCount: Number(stats?.object_count || 0),
            blobCount: Number(stats?.blob_count || 0),
            blobBytes: Number(stats?.blob_bytes || 0),
            metaBytes: Number(stats?.meta_bytes || 0),
            lastUpdatedAtUtc: lastUpdatedSec > 0 ? new Date(lastUpdatedSec * 1000).toISOString() : null,
          },
          devices, events,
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
