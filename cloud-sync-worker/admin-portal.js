// This origin never delegates to the personal account or sync routes.
// A password-derived private key stays in the browser. D1 only stores the
// public key, short-lived challenge digests and hashed portal cookies.
import { adminOperation, mask, windowSeconds } from "./admin-api.js";
import { adminMarkup, adminStyles } from "./admin-layout.js";
import { adminClient } from "./admin-client.js";
import { checkPage, verifyHuman } from "./account-verification.js";
import { webPolicy } from "./account-web.js";
import { mark } from "./account-layout.js";
import { styles } from "./account-styles.js";

export const adminHost="admin.stealthworkspace.win";
const origin="https://"+adminHost;
const checkCookie="__Host-stealth-admin-challenge";
const sessionCookie="__Host-stealth-admin";
const ttl=120;
const now=()=>Math.floor(Date.now()/1000);
const headers={...webPolicy,"cache-control":"private, no-store, no-transform"};
const cookie=(name,value,seconds)=>name+"="+value+"; Path=/; HttpOnly; Secure; SameSite=Strict; Max-Age="+seconds;
function readCookie(req,name) {
  const matches=(req.headers.get("cookie")||"").split(";").map(s=>s.trim()).filter(s=>s.startsWith(name+"="));
  const value=matches.length===1?matches[0].slice(name.length+1):"";
  return /^[0-9a-f]{64}$/.test(value)?value:null;
}
function answer(data,status=200,cookies=[]) {
  const h=new Headers({...headers,"content-type":"application/json; charset=utf-8"});
  for (const item of cookies) h.append("set-cookie",item);
  return new Response(JSON.stringify(data),{headers:h,status});
}
const failure=(status,code,error)=>answer({ok:false,code,error},status);
const missing=()=>new Response(null,{status:404,headers});
const locked=()=>failure(401,"expired","请重新登录管理后台。");
const rejected=()=>failure(403,"login_failed","登录失败，请核对两道密码后重试。");
const limited=()=>{
  const response=failure(429,"limited","登录尝试过多，请在 15 分钟后重试。");
  response.headers.set("retry-after","900");
  return response;
};
const invalid=()=>failure(400,"bad_request","请求格式有误。");
const unpack=hex=>Uint8Array.from(hex.match(/../g),pair=>parseInt(pair,16));
const keys=(obj,expected)=>obj && typeof obj==="object" && !Array.isArray(obj) &&
  Object.keys(obj).sort().join(",")===expected;
const principal=" FROM admin_owners m JOIN accounts a ON a.user_id=m.user_id AND a.verified_at>0 ";
const source=(req,env,api)=>api.privateDigest(env,"admin/ip/"+(req.headers.get("cf-connecting-ip")||"unknown"));
// Both ceilings cover a rolling window. An in-flight verification occupies
// one slot until success. Changing addresses never resets the owner limit.
const available="(SELECT COUNT(*) FROM admin_trials WHERE attempted_at>unixepoch()-900 AND ip_hash=?)<5 "+
  "AND (SELECT COUNT(*) FROM admin_trials WHERE attempted_at>unixepoch()-900)<8";

export async function isAdminOwner(env,uid) {
  return !!await env.SYNC_DB.prepare("SELECT 1"+principal+"WHERE m.slot=1 AND m.user_id=?").bind(uid).first();
}

async function begin(req,env,api,body) {
  if (!keys(body,"verification")) return invalid();
  if (!env.TURNSTILE_SITE_KEY || !env.TURNSTILE_SECRET_KEY || !env.TOKEN_SECRET)
    return failure(503,"offline","管理后台暂时无法登录。");
  try {
    if (!await verifyHuman(req,env,body.verification,"admin",api.readJson))
      return failure(403,"check_required","安全验证未完成，请重新尝试。");
  } catch { return failure(503,"check_unavailable","安全验证暂时不可用，请稍后再试。"); }
  const db=env.SYNC_DB;
  const ip=await source(req,env,api);
  if (!await api.consumeLimit(db,ip,now(),900,8)) return limited();
  const user=await db.prepare("SELECT m.user_id,m.salt,m.verify_key"+principal+"WHERE m.slot=1").first();
  if (!user || !/^[a-f0-9]{32}$/.test(user.salt) || !/^[a-f0-9]{64}$/.test(user.verify_key))
    return failure(503,"offline","管理后台暂时无法登录。");
  if (!await db.prepare("SELECT 1 WHERE "+available).bind(ip).first()) return limited();
  const challenge=api.randomHex(32);
  const token=await api.privateDigest(env,"admin/step/"+challenge);
  const digest=await api.privateDigest(env,"admin/begin/"+token+"/"+challenge+"/"+user.verify_key);
  await db.batch([
    db.prepare("DELETE FROM admin_nonces WHERE expires_at<=unixepoch()"),
    db.prepare("DELETE FROM admin_trials WHERE attempted_at<=unixepoch()-900"),
    db.prepare("DELETE FROM admin_sessions WHERE expires_at<=unixepoch()"),
    db.prepare("DELETE FROM send_limits WHERE window<?").bind(now()-172800),
    db.prepare("INSERT INTO admin_nonces(digest,user_id,expires_at) VALUES (?,?,unixepoch()+?)")
      .bind(digest,user.user_id,ttl)
  ]);
  return answer({challenge,salt:user.salt},200,[cookie(checkCookie,token,ttl)]);
}

async function verify(req,env,api,body,current=null) {
  const fields=current?"challenge,newKey,newSalt,newSignature,signature":"challenge,signature";
  if (!keys(body,fields) || typeof body.challenge!=="string" || !/^[a-f0-9]{64}$/.test(body.challenge) ||
      typeof body.signature!=="string" || !/^[a-f0-9]{128}$/.test(body.signature)) return invalid();
  if (current && (typeof body.newKey!=="string" || !/^[a-f0-9]{64}$/.test(body.newKey) ||
      typeof body.newSalt!=="string" || !/^[a-f0-9]{32}$/.test(body.newSalt) ||
      typeof body.newSignature!=="string" || !/^[a-f0-9]{128}$/.test(body.newSignature))) return invalid();
  const token=readCookie(req,checkCookie);
  if (!token || !await api.verifyHmacHex(env.TOKEN_SECRET,"account-v2/admin/step/"+body.challenge,token)) return rejected();
  const db=env.SYNC_DB;
  const user=await db.prepare("SELECT m.user_id,m.verify_key"+principal+"WHERE m.slot=1").first();
  if (!user || (current && current.userId!==user.user_id)) return rejected();
  const digest=await api.privateDigest(env,"admin/begin/"+token+"/"+body.challenge+"/"+user.verify_key);
  // Consume before signature verification. A failed attempt, a retry or two
  // simultaneous submissions cannot reuse a successful human verification.
  const ip=await source(req,env,api);
  const [reserved,used]=await db.batch([
    db.prepare("INSERT INTO admin_trials(digest,user_id,ip_hash,attempted_at) "+
      "SELECT digest,user_id,?,unixepoch() FROM admin_nonces WHERE digest=? AND user_id=? AND expires_at>unixepoch() AND "+available)
      .bind(ip,digest,user.user_id,ip),
    db.prepare("DELETE FROM admin_nonces WHERE digest=? AND user_id=? AND expires_at>unixepoch()").bind(digest,user.user_id)
  ]);
  if (used.meta.changes!==1) return rejected();
  if (reserved.meta.changes!==1) return limited();
  const key=await crypto.subtle.importKey("raw",unpack(user.verify_key),"Ed25519",false,["verify"]);
  const message=new TextEncoder().encode(current
    ? ["Stealth Admin change v1",origin,body.challenge,current.sessionId,body.newSalt,body.newKey].join("\n")
    : "Stealth Admin v1\n"+origin+"\n"+body.challenge);
  if (!await crypto.subtle.verify("Ed25519",key,unpack(body.signature),message)) return rejected();
  if (current) return changeKey(db,current,user,body,message,digest);
  const id=api.randomHex(32), secret=api.randomHex(32);
  const tokenHash=await api.privateDigest(env,"admin/session/"+id+"/"+secret);
  const [issued]=await db.batch([db.prepare(
    "INSERT INTO admin_sessions(id,user_id,key_id,token_hash,created_at,expires_at) "+
    "SELECT ?,m.user_id,m.verify_key,?,unixepoch(),unixepoch()+?"+principal+
    "WHERE m.slot=1 AND m.user_id=? AND m.verify_key=?"
  ).bind(id,tokenHash,windowSeconds,user.user_id,user.verify_key),
    db.prepare("DELETE FROM admin_trials WHERE digest=?").bind(digest)
  ]);
  if (issued.meta.changes!==1) return rejected();
  return answer({session:id,expiresIn:windowSeconds},200,[
    cookie(checkCookie,"",0),cookie(sessionCookie,secret,windowSeconds)
  ]);
}

// Key changes require a live admin session, a fresh human challenge and
// distinct signatures from both the current and replacement credentials.
// Verify both before atomically replacing the public key and retiring sessions.
async function changeKey(db,current,user,body,message,digest) {
  if (body.newKey===user.verify_key || /^0+$/.test(body.newKey)) return invalid();
  try {
    const key=await crypto.subtle.importKey("raw",unpack(body.newKey),"Ed25519",false,["verify"]);
    if (!await crypto.subtle.verify("Ed25519",key,unpack(body.newSignature),message)) return rejected();
  } catch { return invalid(); }
  const [updated]=await db.batch([
    db.prepare("UPDATE admin_owners SET salt=?,verify_key=? WHERE slot=1 AND user_id=? AND verify_key=? "+
      "AND EXISTS (SELECT 1 FROM admin_sessions s JOIN accounts a ON a.user_id=s.user_id AND a.verified_at>0 "+
      "WHERE s.id=? AND s.user_id=admin_owners.user_id AND s.key_id=admin_owners.verify_key AND s.expires_at>unixepoch())")
      .bind(body.newSalt,body.newKey,current.userId,user.verify_key,current.sessionId),
    db.prepare("DELETE FROM admin_sessions WHERE user_id=? AND key_id=? AND EXISTS "+
      "(SELECT 1 FROM admin_owners WHERE user_id=? AND verify_key=?)")
      .bind(current.userId,user.verify_key,current.userId,body.newKey),
    db.prepare("DELETE FROM admin_nonces WHERE user_id=? AND EXISTS "+
      "(SELECT 1 FROM admin_owners WHERE user_id=? AND verify_key=?)").bind(current.userId,current.userId,body.newKey),
    db.prepare("DELETE FROM admin_trials WHERE digest=?").bind(digest)
  ]);
  if (updated.meta.changes!==1) return locked();
  return answer({ok:true},200,[cookie(checkCookie,"",0),cookie(sessionCookie,"",0)]);
}

async function active(req,env,api) {
  const id=req.headers.get("x-stealth-session"),token=readCookie(req,sessionCookie);
  if (!token || !id || !/^[0-9a-f]{64}$/.test(id)) return null;
  const hash=await api.privateDigest(env,"admin/session/"+id+"/"+token);
  return env.SYNC_DB.prepare(
    "SELECT m.user_id AS userId,s.id AS sessionId,s.created_at AS created,s.expires_at AS expiry,u.email"+
    principal+"JOIN admin_sessions s ON m.user_id=s.user_id AND s.key_id=m.verify_key JOIN users u ON u.id=m.user_id "+
    "WHERE m.slot=1 AND s.id=? AND s.token_hash=? AND s.expires_at>unixepoch()"
  ).bind(id,hash).first();
}

export async function adminPortal(req,env,url,api) {
  if (url.origin!==origin) return missing();
  const path=url.pathname;
  if (req.method==="GET" || req.method==="HEAD") {
    const head=req.method==="HEAD";
    if (["/account/check/web","/account/check.css","/account/check.js"].includes(path)) return checkPage(path,env,head,true);
    const asset=path==="/"?[adminMarkup,"text/html"]:
      path==="/account/app.css"?[styles,"text/css"]:
      path==="/account/admin.css"?[adminStyles,"text/css"]:
      path==="/account/admin.js"?[adminClient,"text/javascript"]:
      path==="/account/brand.svg"||path==="/favicon.ico"?[mark,"image/svg+xml"]:null;
    if (!asset) return missing();
    return new Response(head?null:asset[0],{headers:{...headers,"content-type":asset[1]+"; charset=utf-8","content-language":"zh-CN"}});
  }
  if (req.method!=="POST" || !["/auth/begin","/auth/verify","/auth/change","/auth/logout","/auth/overview","/admin/list","/admin/quota"].includes(path))
    return missing();
  const site=req.headers.get("sec-fetch-site");
  if (req.headers.get("origin")!==origin || (site && site!=="same-origin") || req.headers.has("authorization") ||
      req.headers.get("x-stealth-admin")!=="1" || req.headers.has("x-stealth-web"))
    return failure(403,"origin","请从管理后台操作。");
  if (req.headers.get("content-type")?.split(";")[0].trim().toLowerCase()!=="application/json")
    return failure(415,"type","请求格式无效。");
  const body=await api.readJson(req,path==="/auth/begin"?4096:2048);
  if (path==="/auth/begin") return begin(req,env,api,body);
  if (path==="/auth/verify") return verify(req,env,api,body);
  const session=await active(req,env,api);
  if (!session) return locked();
  if (path==="/auth/change") return verify(req,env,api,body,session);
  if (path==="/auth/logout") {
    await env.SYNC_DB.prepare("DELETE FROM admin_sessions WHERE id=? AND user_id=?").bind(session.sessionId,session.userId).run();
    return answer({ok:true},200,[cookie(sessionCookie,"",0)]);
  }
  if (path==="/auth/overview") return answer({email:mask(session.email),expiresIn:Math.max(0,session.expiry-now())});
  return adminOperation(path.slice(1),env.SYNC_DB,session,body,{answer,failure});
}
