// Offline test harness only. Never imported by the Worker entry point.
import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { pbkdf2Sync,randomBytes } from "node:crypto";
import worker from "./worker.js";
export function fixture() {
  const sqlite = new DatabaseSync(":memory:");
  sqlite.exec(readFileSync(new URL("./schema.sql", import.meta.url), "utf8"));
  const db = {
    prepare(sql) {
      const stmt = sqlite.prepare(sql);
      const wrap = args => ({
        bind: (...values) => wrap(values),
        run: () => /^\s*SELECT\b/i.test(sql)
          ? { results:stmt.all(...args), meta:{ changes:0 } }
          : { meta: { changes: stmt.run(...args).changes } },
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
  async function seedLegacy(input) {
    const salt=randomBytes(16), now=Math.floor(Date.now()/1000);
    const verifier=pbkdf2Sync(Buffer.from(input.authHashHex,"hex"),salt,100000,32,"sha256");
    sqlite.prepare("INSERT INTO users (id,email,kdf_salt,kdf_iterations,server_salt,auth_verifier,created_at,updated_at) VALUES (?,?,?,?,?,?,?,?)")
      .run(crypto.randomUUID(),input.email.toLowerCase(),input.kdfSaltHex,input.kdfIterations??600000,salt.toString("hex"),verifier.toString("hex"),now,now);
    return api("/v1/auth/login","POST",input);
  }
  const inbox = [];
  function capture(message) {
    if(!message.to.endsWith("@example.invalid")) throw new Error("Synthetic recipients only");
    inbox.push({ ...message, code: message.text.match(/\b\d{6}\b/)[0] });
  }
  function enableEmail() {
    env.MAIL_FROM = "stealth@example.invalid";
    env.EMAIL = { async send(message) { capture(message); } };
  }
  // For tests that model the old restricted sender, replace the provider
  // at the HTTP boundary instead of adding a verification exception to the Worker.
  function testSender() {
    delete env.EMAIL;
    env.RESEND_API_KEY = crypto.randomUUID();
    env.MAIL_FROM = "Stealth <onboarding@resend.dev>";
    return async (url,init) => {
      if (url !== "https://api.resend.com/emails" || init?.method !== "POST" ||
          init.headers.authorization !== "Bearer " + env.RESEND_API_KEY) throw new Error("Unexpected request");
      capture(JSON.parse(init.body));
      return Response.json({ id:crypto.randomUUID() });
    };
  }
  const objects = new Map();
  function enableR2() {
    env.SYNC_R2 = {
      async put(key, body, options) {
        const bytes = new Uint8Array(await new Response(body).arrayBuffer());
        const digest = await crypto.subtle.digest("SHA-256", bytes);
        if (options?.sha256 && options.sha256 !== Buffer.from(digest).toString("hex")) throw new Error("checksum");
        const value = { size: bytes.length, checksums: {sha256: digest}, body: bytes };
        objects.set(key,value);
        return value;
      },
      async get(key) { return objects.get(key) ?? null; },
      async head(key) { return objects.get(key) ?? null; },
      async delete(key) { objects.delete(key); }
    };
  }
  return { sqlite, db, env, api, seedLegacy, inbox, enableEmail, testSender, enableR2, objects };
}
