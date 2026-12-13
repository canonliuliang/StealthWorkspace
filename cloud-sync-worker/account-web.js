import { mark, markup } from "./account-layout.js";
import { styles } from "./account-styles.js";
import { client } from "./account-client.js";
import { checkPage, mailPolicy } from "./account-verification.js";
import { adminOperation, adminOrigin, canManage, mask } from "./admin-api.js";
import { storageFor } from "./storage-quota.js";
import { adminMarkup, adminStyles } from "./admin-layout.js";
import { adminClient } from "./admin-client.js";

const cookieName = "__Host-stealth-account";
export const WEB_LIFETIME = 12 * 60 * 60;
const cookie = (value, seconds) =>
  cookieName + "=" + value + "; Path=/; Secure; HttpOnly; SameSite=Strict; Max-Age=" + seconds;
const expire = () => ({ "set-cookie": cookie("", 0) });
const webPolicy = {
  "cache-control": "private, no-store",
  "content-security-policy": "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; frame-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'; object-src 'none'",
  "cross-origin-opener-policy": "same-origin",
  "cross-origin-resource-policy": "same-origin",
  "referrer-policy": "no-referrer",
  "permissions-policy": "camera=(), microphone=(), geolocation=(), payment=()",
  "x-content-type-options": "nosniff",
  "x-frame-options": "DENY",
  "x-robots-tag": "noindex, nofollow, noarchive"
};

export async function accountPage(request, path, env, sha256Hex) {
  if (request.method !== "GET" && request.method !== "HEAD") return null;
  if (path === "/account/check/web" || path === "/account/check/desktop" ||
      path === "/account/check.js" || path === "/account/check.css")
    return checkPage(path, env, request.method === "HEAD");
  if (path === "/health") {
    // Preserve the API for desktop clients, probes and explicit JSON consumers.
    const accept = request.headers.get("accept") || "";
    const doc = request.headers.get("sec-fetch-dest");
    const accepts = type => accept.toLowerCase().split(",").some(entry => {
      const [mime,...params] = entry.trim().split(";");
      return mime.trim() === type && !params.some(p => /^\s*q\s*=\s*0(?:\.0*)?\s*$/i.test(p));
    });
    if ((doc && doc !== "document") || !accepts("text/html") || accepts("application/json")) return null;
    return new Response(null, { status:302, headers:{...webPolicy, location:"/", vary:"Accept, Sec-Fetch-Dest"} });
  }
  let body, type;
  if (["/admin","/admin/","/account/admin.js","/account/admin.css"].includes(path)) {
    const url=new URL(request.url);
    if (!adminOrigin(url)) return new Response(null,{status:404,headers:webPolicy});
    if (path==="/account/admin.js") [body,type]=[adminClient,"text/javascript"];
    else if (path==="/account/admin.css") [body,type]=[adminStyles,"text/css"];
    else {
      const current=await webSession(request,env.SYNC_DB,sha256Hex);
      if (!canManage(url,current))
        return new Response(null,{status:302,headers:{...webPolicy,location:current?"/":"/?admin"}});
      [body,type]=[adminMarkup,"text/html"];
    }
  }
  else if (path === "/" || path === "/account" || path === "/account/") [body, type] = [markup, "text/html"];
  else if (path === "/account/app.css") [body, type] = [styles, "text/css"];
  else if (path === "/account/app.js") [body, type] = [client, "text/javascript"];
  else if (path === "/account/brand.svg" || path === "/favicon.ico") [body,type] = [mark, "image/svg+xml"];
  else return null;
  return new Response(request.method === "HEAD" ? null : body, {
    headers:{...webPolicy, "content-type":type + "; charset=utf-8", "content-language":"zh-CN"}
  });
}

export function browserName(request) {
  const ua = (request.headers.get("user-agent") || "").slice(0, 600);
  const os = /iPhone|iPod/.test(ua) ? "iPhone" : /iPad/.test(ua) ? "iPad" :
    /Android/.test(ua) ? "Android" : /Macintosh/.test(ua) ? "Mac" :
    /Windows/.test(ua) ? "Windows" : /Linux/.test(ua) ? "Linux" : "网页";
  const name = /MicroMessenger/.test(ua) ? "微信" : /Edg(?:A|iOS)?\//.test(ua) ? "Edge" :
    /Firefox|FxiOS/.test(ua) ? "Firefox" : /Chrome|CriOS/.test(ua) ? "Chrome" :
    /Safari/.test(ua) ? "Safari" : "浏览器";
  return os + " · " + name;
}

function answer(body, status=200, extra={}) {
  return new Response(JSON.stringify(body), {
    status, headers:{...webPolicy, "content-type":"application/json; charset=utf-8", ...extra}
  });
}

export function browserSignedIn(token) {
  return answer({ok:true}, 200, {"set-cookie":cookie(token, WEB_LIFETIME)});
}

const failure = (status,code,error,headers) => answer({ok:false,code,error},status,headers);
const stale = () => failure(401,"expired","登录已失效，请重新登录。",expire());
const changed = () => failure(409,"changed","浏览器中的账号已切换，请刷新后重试。");
const badRequest = () => failure(400,"bad_request","请检查输入后重试。");
const epoch = () => Math.floor(Date.now()/1000);

async function webSession(request, db, sha256Hex) {
  const token = (request.headers.get("cookie") || "").split(";")
    .map(v=>v.trim()).find(v=>v.startsWith(cookieName+"="))?.slice(cookieName.length+1);
  if (!token) return null;
  const m = /^web\.([0-9a-f-]{36})\.[0-9a-f]{64}$/.exec(token);
  if (!m) return false;
  const hash = await sha256Hex(new TextEncoder().encode(token));
  const now = epoch();
  const row = await db.prepare(
    "SELECT s.id AS sessionId, s.user_id AS userId, s.device_name AS deviceName, s.last_seen_at AS seen, s.expires_at AS expiry, " +
    "s.created_at AS created, u.email, u.revision, u.updated_at AS updated, a.bound, a.snapshot," +
    "EXISTS(SELECT 1 FROM service_admins m WHERE m.user_id=s.user_id AND a.verified_at>0) AS admin " +
    "FROM sessions s JOIN users u ON s.user_id=u.id JOIN accounts a ON a.user_id=u.id " +
    "JOIN account_sessions c ON s.id=c.id AND c.vault_access=0 " +
    "WHERE s.id=? AND s.token_hash=? AND s.expires_at>? AND s.app_version='Web'"
  ).bind(m[1],hash,now).first();
  if (!row) return false;
  if (now-row.seen>=60) await db.prepare("UPDATE sessions SET last_seen_at=? WHERE id=? AND user_id=?")
    .bind(now,row.sessionId,row.userId).run();
  return row;
}

// Count only ciphertext referenced by the committed version. A stalled upload
// or a retained previous version must not appear as a newer, larger backup.
async function snapshotSize(db,session) {
  if (!session.bound || !session.revision) return 0;
  let result;
  if (session.snapshot) {
    const prefix = "sync-v2/"+session.snapshot+"/";
    result = await db.prepare(
      "SELECT COALESCE(SUM(byte_length),0) AS bytes FROM sync_objects WHERE user_id=? " +
      "AND storage_kind IN ('d1','r2') AND (object_key IN (?,?) OR object_key IN " +
      "(SELECT object_key FROM snapshot_parts WHERE user_id=? AND snapshot=?))"
    ).bind(session.userId,prefix+"catalog",prefix+"manifest",session.userId,session.snapshot).first();
  } else {
    result = await db.prepare(
      "SELECT COALESCE(SUM(byte_length),0) AS bytes FROM sync_objects WHERE user_id=? " +
      "AND storage_kind IN ('d1','r2') AND object_key LIKE 'sync-v1/%'"
    ).bind(session.userId).first();
  }
  return Number(result.bytes);
}

async function overview(env,session,listActiveDevices,service,url) {
  const db=env.SYNC_DB;
  const [bytes,devices,history,quota]=await Promise.all([
    snapshotSize(db,session),
    listActiveDevices(env,session.userId,session.sessionId),
    db.prepare("SELECT device,kind,happened_at AS at FROM account_events WHERE user_id=? " +
      "ORDER BY happened_at DESC,rowid DESC LIMIT 20").bind(session.userId).all(),
    storageFor(db,session.userId)
  ]);
  if (!devices.some(d=>d.isCurrent)) return stale();
  return answer({
    signedIn:true, service, email:mask(session.email), expiresIn:Math.max(0,session.expiry-epoch()),
    quota,...(canManage(url,session) ? {admin:true} : {}),
    sync:{
      linked:!!session.bound, revision:Number(session.revision), bytes,
      updated:session.bound && session.revision>0 ? new Date(session.updated*1000).toISOString() : null
    },
    devices:devices.map(({sessionId,deviceName,appVersion,isCurrent,createdAtUtc,lastSeenAtUtc,expiresAtUtc})=>
      ({id:sessionId,name:deviceName,version:appVersion,current:isCurrent,
        created:createdAtUtc,seen:lastSeenAtUtc,expires:expiresAtUtc})),
    events:(history.results || []).map(e=>({device:e.device,kind:e.kind,at:new Date(e.at*1000).toISOString()}))
  });
}

export async function accountAPI(request, env, url, api) {
  const path=url.pathname.slice("/account/api/".length);
  const get=request.method==="GET";
  const origin=request.headers.get("origin");
  const site=request.headers.get("sec-fetch-site");
  if (request.headers.get("x-stealth-web")!=="1" || (site && site!=="same-origin") ||
      ((!get || origin!==null) && origin!==url.origin) || request.headers.has("authorization") ||
      (url.protocol!=="https:" && !["localhost","127.0.0.1","[::1]"].includes(url.hostname)))
    return failure(403,"origin","请从 Stealth 账号页操作。");
  if (get ? path!=="overview" : request.method!=="POST" ||
      !["code","verify","logout","rename","revoke","revoke-others","admin/list","admin/quota"].includes(path))
    return failure(404,"not_found","操作不存在。");
  if (!get && request.headers.get("content-type")?.split(";")[0]?.trim().toLowerCase()!=="application/json")
    return failure(415,"type","请求格式无效。");
  const db=env.SYNC_DB;
  const current=await webSession(request,db,api.sha256Hex);
  const mail=mailPolicy(env);
  const service={
    email:mail.ready,
    test:mail.test,
    ...(mail.required ? {humanVerification:true} : {}),
    storage:env.SYNC_R2?"R2":"D1"
  };
  if (get) {
    if (current===false) return stale();
    if (!current) return answer({signedIn:false,service});
    return overview(env,current,api.listActiveDevices,service,url);
  }
  if (path==="code" || path==="verify") {
    if (current) return changed();
    return path==="code" ? api.startEmail(request,env,true) : api.verifyEmail(request,env,true);
  }
  if (!current) return stale();
  // An older tab must never perform a mutation on a newly signed-in account.
  if (request.headers.get("x-stealth-session")!==current.sessionId) return changed();
  if (path.startsWith("admin/")) {
    if (!canManage(url,current)) return failure(403,"denied","没有管理权限。");
    return adminOperation(path,db,current,await api.readJson(request,2048),{answer,failure});
  }
  const body=await api.readJson(request,1024);
  const sid=current.sessionId, uid=current.userId;
  if (path==="logout") {
    const out=await db.prepare("DELETE FROM sessions WHERE id=? AND user_id=?").bind(sid,uid).run();
    if (out.meta.changes) await api.audit(env,current,"logout");
    return answer({ok:true},200,expire());
  }
  if (path==="rename") {
    const name=typeof body?.name==="string"?body.name.trim():"";
    if (!name || name.length>64 || /[\p{C}]/u.test(name)) return failure(400,"name","请输入 1 到 64 个字符的设备名称。");
    const out=await db.prepare("UPDATE sessions SET device_name=? WHERE id=? AND user_id=? AND expires_at>?")
      .bind(name,sid,uid,epoch()).run();
    if (!out.meta.changes) return stale();
    await api.audit(env,{...current,deviceName:name},"rename");
    return answer({ok:true});
  }
  const all=path==="revoke-others";
  if (!all && (typeof body?.id!=="string" || !/^[A-Za-z0-9_-]{8,64}$/.test(body.id) || body.id===sid)) return badRequest();
  const count=await api.revokeActiveDevices(db,uid,sid,all?null:body.id);
  if (!count && !all) return failure(404,"gone","设备已退出，请刷新列表。");
  if (count) await api.audit(env,current,all?"revoke_others":"revoke");
  return answer({ok:true,count});
}
