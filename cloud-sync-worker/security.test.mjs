import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import test from "node:test";
import worker, { reserveAuthAttempt } from "./worker.js";

function fixture() {
  const sqlite = new DatabaseSync(":memory:");
  sqlite.exec(readFileSync(new URL("./schema.sql", import.meta.url), "utf8"));
  const db = {
    prepare(sql) {
      const stmt = sqlite.prepare(sql);
      const wrap = args => ({
        bind: (...values) => wrap(values),
        run: () => ({ meta: { changes: stmt.run(...args).changes } }),
        first: () => stmt.get(...args),
        all: () => ({ results: stmt.all(...args) })
      });
      return wrap([]);
    },
    batch(statements) {
      sqlite.exec("BEGIN");
      try {
        const results = statements.map(stmt => stmt.run());
        sqlite.exec("COMMIT");
        return results;
      } catch (error) {
        sqlite.exec("ROLLBACK");
        throw error;
      }
    }
  };
  const env = { SYNC_DB: db, TOKEN_SECRET: crypto.randomUUID() };
  async function api(path, method, payload, token, extraHeaders = {}) {
    const headers = token ? { ...extraHeaders, authorization: "Bearer " + token } : extraHeaders;
    const body = payload instanceof Uint8Array ? payload : JSON.stringify(payload);
    return worker.fetch(new Request("https://fixture.invalid" + path, { method, body, headers }), env);
  }
  return { sqlite, db, env, api };
}

test("the final admission starts a durable cooldown and its expiry permits the next reservation", async t => {
  const { db, sqlite } = fixture();
  t.after(() => sqlite.close());
  sqlite.exec("INSERT INTO users (id,email,kdf_salt,kdf_iterations,server_salt,auth_verifier,created_at,updated_at,failed_attempts) VALUES ('u','u@example.invalid','',600000,'','v',0,0,7)");
  assert.equal(await reserveAuthAttempt(db, "u", "v", 100), true);
  assert.equal(await reserveAuthAttempt(db, "u", "v", 100), false);
  assert.equal(await reserveAuthAttempt(db, "u", "v", 399), false);
  assert.equal(await reserveAuthAttempt(db, "u", "v", 400), true);
  assert.equal(await reserveAuthAttempt(db, "u", "outdated", 401), false);
});

test("rotation keeps the current session and revokes the other device", async t => {
  const { api, sqlite } = fixture();
  t.after(() => sqlite.close());
  const credentials = { email: "owner@example.invalid", kdfIterations: 600000,
    kdfSaltHex: "12".repeat(16), authHashHex: "34".repeat(32) };
  const registration = await api("/v1/auth/register", "POST", { ...credentials, deviceId: "first" });
  assert.equal(registration.status, 201);
  const first = (await registration.json()).accessToken;
  const login = await api("/v1/auth/login", "POST", { ...credentials, deviceId: "second" });
  assert.equal(login.status, 200);
  const second = (await login.json()).accessToken;
  const rotated = await api("/v1/auth/rotate", "POST", { currentAuthHashHex: credentials.authHashHex,
    newAuthHashHex: "56".repeat(32), newKdfSaltHex: "78".repeat(16), newKdfIterations: 600000 }, second);
  assert.equal(rotated.status, 200);
  assert.equal((await api("/v1/auth/me", "GET", undefined, first)).status, 401);
  assert.equal((await api("/v1/auth/me", "GET", undefined, second)).status, 200);
});

test("oversize JSON receives a bounded client error before storage access", async t => {
  const { api, sqlite } = fixture();
  t.after(() => sqlite.close());
  assert.equal((await api("/v1/auth/kdf", "POST", { email: "测".repeat(23000) })).status, 413);
});

test("D1 object replacement commits the chunk set together", async t => {
  const { api, sqlite } = fixture();
  t.after(() => sqlite.close());
  const registration = await api("/v1/auth/register", "POST", { email: "archive@example.invalid",
    kdfSaltHex: "12".repeat(16), authHashHex: "34".repeat(32) });
  const token = (await registration.json()).accessToken;
  const path = "/v1/sync/catalog";
  assert.equal((await api(path, "PUT", new Uint8Array([10, 20]), token)).status, 200);
  sqlite.exec("CREATE TRIGGER storage_failure BEFORE INSERT ON sync_chunks BEGIN SELECT RAISE(ABORT, 'offline fixture'); END");
  assert.equal((await api(path, "PUT", new Uint8Array([30]), token)).status, 500);
  assert.deepEqual(Array.from(sqlite.prepare("SELECT data FROM sync_chunks").get().data), [10, 20]);
  assert.equal(sqlite.prepare("SELECT byte_length FROM sync_objects").get().byte_length, 2);
});

test("D1 bounded staged writes and paged reads preserve the maximum supported object", async t => {
  const { api, sqlite } = fixture();
  t.after(() => sqlite.close());
  const registered = await api("/v1/auth/register", "POST", { email: "chunks@example.invalid",
    kdfSaltHex: "12".repeat(16), authHashHex: "34".repeat(32) });
  const token = (await registered.json()).accessToken;
  const path = "/v1/sync/blobs/fixture.svault";
  const bytes = new Uint8Array(25 * 1024 * 1024);
  for (let i = 0; i < bytes.length; i += 512 * 1024) bytes[i] = i / (512 * 1024) + 1;
  assert.equal((await api(path, "PUT", bytes, token)).status, 200);
  assert.equal((await api(path, "HEAD", undefined, token)).headers.get("content-length"), String(bytes.length));
  const received = await api(path, "GET", undefined, token);
  assert.equal(received.status, 200);
  assert.deepEqual(new Uint8Array(await received.arrayBuffer()), bytes);
  assert.equal(sqlite.prepare("SELECT COUNT(*) AS n FROM sync_objects WHERE storage_kind='staging'").get().n, 0);
  sqlite.exec("CREATE TRIGGER fail_stage BEFORE INSERT ON sync_chunks WHEN NEW.chunk_index=2 BEGIN SELECT RAISE(ABORT, 'fixture'); END");
  assert.equal((await api(path, "PUT", bytes.subarray(0, 1048577), token)).status, 500);
  assert.equal(sqlite.prepare("SELECT COUNT(*) AS n FROM sync_objects WHERE storage_kind='staging'").get().n, 0);
  assert.equal((await api(path, "HEAD", undefined, token)).headers.get("content-length"), String(bytes.length));
  sqlite.exec("UPDATE sync_chunks SET data=zeroblob(length(data)) WHERE chunk_index=1");
  assert.equal((await api(path, "GET", undefined, token)).status, 503);
  sqlite.exec("DELETE FROM sync_chunks WHERE chunk_index=1");
  for (const method of ["HEAD","GET"]) assert.equal((await api(path, method, undefined, token)).status, 503);
});

test("R2 binding and deletion failures preserve the metadata until successful retry", async t => {
  const { api, sqlite, env } = fixture();
  t.after(() => sqlite.close());
  const registered = await api("/v1/auth/register", "POST", { email: "bucket@example.invalid",
    kdfSaltHex: "12".repeat(16), authHashHex: "34".repeat(32) });
  const token = (await registered.json()).accessToken;
  const path = "/v1/sync/blobs/r2.svault";
  const contents = new Map();
  let busy = true;
  const r2 = {
    async put(key, body, options) {
      const bytes = new Uint8Array(await new Response(body).arrayBuffer());
      const digest = await crypto.subtle.digest("SHA-256", bytes);
      assert.equal(options.sha256, Buffer.from(digest).toString("hex"));
      contents.set(key, {size: bytes.length, checksums: {sha256: digest}, body: bytes});
      return {size: bytes.length};
    },
    async head(key) { return contents.get(key) || null; },
    async get(key) { return contents.get(key) || null; },
    async delete(key) { if (busy) throw new Error("fixture storage busy"); contents.delete(key); }
  };
  env.SYNC_R2 = r2;
  const bytes = new Uint8Array([11,22]);
  const sha = Buffer.from(await crypto.subtle.digest("SHA-256", bytes)).toString("hex");
  assert.equal((await api(path, "PUT", bytes, token, {"x-stealth-sha256": sha})).status, 200);
  assert.equal((await api(path, "HEAD", undefined, token)).headers.get("x-stealth-sha256"), sha);
  sqlite.prepare("UPDATE sync_objects SET sha256=?").run("0".repeat(64));
  assert.equal((await api(path, "GET", undefined, token)).status, 503);
  sqlite.prepare("UPDATE sync_objects SET sha256=?").run(sha);
  delete env.SYNC_R2;
  for (const method of ["GET","HEAD","DELETE"]) assert.equal((await api(path, method, undefined, token)).status, 503);
  env.SYNC_R2 = r2;
  assert.equal((await api(path, "DELETE", undefined, token)).status, 503);
  assert.equal(sqlite.prepare("SELECT storage_kind FROM sync_objects").get().storage_kind, "r2");
  assert.deepEqual(new Uint8Array(await (await api(path, "GET", undefined, token)).arrayBuffer()), new Uint8Array([11,22]));
  busy = false;
  assert.equal((await api(path, "DELETE", undefined, token)).status, 204);
  assert.equal((await api(path, "GET", undefined, token)).status, 404);
});
