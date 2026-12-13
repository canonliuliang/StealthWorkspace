// Only the verified, cookie-authenticated web session on the account origin
// can use this role. The public sync origin and desktop tokens never qualify.
export const adminOrigin = url => url.origin==="https://id.stealthworkspace.win" ||
  ["localhost","127.0.0.1","[::1]"].includes(url.hostname);
export const canManage = (url,session) => adminOrigin(url) && session?.admin===1;
const windowSeconds=15*60;
const pageSize=20;
const ref="substr(replace(u.id,'-',''),1,12)";
const fields=(input,names)=>input && typeof input==="object" && !Array.isArray(input) &&
  Object.keys(input).every(key=>names.includes(key));
const validRef=value=>typeof value==="string" && /^[a-f0-9]{12}$/.test(value);
const validLimit=value=>Number.isSafeInteger(value) && value>=0 && value%1000000===0;
const now=()=>Math.floor(Date.now()/1000);

export function mask(email) {
  const [local,domain]=email.split("@");
  return Array.from(local).slice(0, Math.min(2,Math.max(1,local.length-1))).join("")+"•••@"+domain;
}

async function list(db,current,body,{answer,failure}) {
  const {query="",page=0,filter="all"}=body || {};
  if (!fields(body,["query","page","filter"]) || typeof query!=="string" || query.length>254 ||
      !Number.isSafeInteger(page) || page<0 || page>10000000 || !["all","custom","full"].includes(filter))
    return failure(400,"bad_request","请检查查询条件。");

  const search=query.trim().toLowerCase().replace(/^#(?=[a-f0-9]{12}$)/,"");
  const where=(search ? validRef(search) ? " AND "+ref+"=?" : " AND u.email=?" : "") +
    (filter==="custom" ? " AND q.override_bytes IS NOT NULL" : filter==="full" ? " AND q.used_bytes>=q.limit_bytes" : "");
  const args=search ? [search] : [];
  const from=" FROM users u JOIN storage_usage q ON q.user_id=u.id LEFT JOIN accounts a ON a.user_id=u.id WHERE 1";
  // One read transaction for counts, the displayed rows and the optimistic
  // revision. Never select credential fields, device identities or object keys.
  const [summary,matched,users,history]=await db.batch([
    db.prepare(
      "SELECT p.revision,p.default_bytes AS defaultBytes," +
      "(SELECT COUNT(*) FROM users) AS users,(SELECT COUNT(*) FROM accounts WHERE verified_at>0) AS verified," +
      "(SELECT COUNT(*) FROM accounts WHERE bound=1) AS linked," +
      "(SELECT COUNT(*) FROM storage_overrides) AS custom," +
      "(SELECT COALESCE(SUM(byte_length),0) FROM sync_objects WHERE storage_kind<>'staging') AS usedBytes," +
      "(SELECT COUNT(*) FROM storage_usage WHERE used_bytes>=limit_bytes) AS full " +
      "FROM storage_policy p JOIN service_admins m ON m.user_id=? WHERE p.id=1"
    ).bind(current.userId),
    db.prepare("SELECT COUNT(*) AS n"+from+where).bind(...args),
    db.prepare("SELECT "+ref+" AS ref,u.email,u.created_at AS created,a.verified_at AS verified,a.bound," +
      "q.used_bytes AS usedBytes,q.limit_bytes AS limitBytes,q.override_bytes AS overrideBytes," +
      "(u.id=?) AS self,(SELECT COUNT(*) FROM sessions s WHERE s.user_id=u.id AND s.expires_at>unixepoch()) AS sessions" +
      from+where+" ORDER BY u.created_at DESC,u.id LIMIT ? OFFSET ?").bind(current.userId,...args,pageSize,page*pageSize),
    db.prepare(
      "SELECT c.revision,c.changed_at AS at,c.old_bytes AS oldBytes,c.new_bytes AS newBytes," +
      "CASE WHEN c.actor=? THEN '我' ELSE '#'||substr(replace(c.actor,'-',''),1,12) END AS actor," +
      "c.target IS NOT NULL AS individual,"+ref+" AS ref,u.email FROM storage_changes c " +
      "LEFT JOIN users u ON u.id=c.target ORDER BY c.revision DESC LIMIT 8"
    ).bind(current.userId)
  ]);
  const stats=summary.results[0];
  if (!stats) return failure(403,"denied","没有管理权限。");
  const redacted=({email,...row})=>({...row,email:email ? mask(email) : null});
  return answer({stats,page,pageSize,matched:matched.results[0].n,users:users.results.map(redacted),
    history:history.results.map(redacted),editSeconds:Math.max(0,current.created+windowSeconds-now())});
}

async function change(db,current,body,{answer,failure}) {
  const {scope,ref:target,limitBytes,revision}=body || {};
  const perUser=scope==="user";
  if (!fields(body,["scope","ref","limitBytes","revision"]) || !Number.isSafeInteger(revision) || revision<0 ||
      (perUser ? !validRef(target) : scope!=="default" || target!==undefined) ||
      !(perUser && limitBytes===null) && !validLimit(limitBytes))
    return failure(400,"bad_request","请输入整数 MB，或为单个账号恢复默认额度。");
  if (current.created+windowSeconds<=now())
    return failure(403,"reauth","登录已超过 15 分钟，请重新验证邮箱后修改额度。");

  const changeId=crypto.randomUUID();
  // A short public reference must resolve to exactly one user. Recheck the
  // role, live session and revision inside the same transaction as the audit.
  const lookup=perUser ? "(SELECT MIN(u.id) FROM users u WHERE "+ref+"=? HAVING COUNT(*)=1)" : "NULL";
  const audit=db.prepare(
    "INSERT INTO storage_changes(revision,change_id,actor,target,old_bytes,new_bytes,changed_at) " +
    "SELECT p.revision+1,?,s.user_id,t.uid,"+(perUser ? "o.limit_bytes" : "p.default_bytes")+",?,unixepoch() " +
    "FROM storage_policy p JOIN sessions s ON s.id=? AND s.user_id=? " +
    "JOIN service_admins m ON m.user_id=s.user_id JOIN account_sessions a ON a.id=s.id AND a.vault_access=0 " +
    "JOIN (SELECT "+lookup+" AS uid) t LEFT JOIN storage_overrides o ON o.user_id=t.uid " +
    "WHERE p.id=1 AND p.revision=? AND s.app_version='Web' AND s.expires_at>unixepoch() AND s.created_at>unixepoch()-? " +
    (perUser ? "AND t.uid IS NOT NULL" : "")
  ).bind(changeId,limitBytes,current.sessionId,current.userId,...(perUser?[target]:[]),revision,windowSeconds);
  const ops=[audit,db.prepare(
    "UPDATE storage_policy SET revision=revision+1"+(perUser ? "" : ",default_bytes=?")+
    " WHERE id=1 AND EXISTS(SELECT 1 FROM storage_changes WHERE change_id=?)"
  ).bind(...(perUser?[]:[limitBytes]),changeId)];
  if (perUser) ops.push(db.prepare(limitBytes===null
    ? "DELETE FROM storage_overrides WHERE user_id=(SELECT target FROM storage_changes WHERE change_id=?)"
    : "INSERT INTO storage_overrides(user_id,limit_bytes) SELECT target,new_bytes FROM storage_changes WHERE change_id=? " +
      "ON CONFLICT(user_id) DO UPDATE SET limit_bytes=excluded.limit_bytes"
  ).bind(changeId));
  const result=await db.batch(ops);
  if (!result[0].meta.changes) return failure(409,"stale_policy","账号或额度已变更，请刷新列表后再试。");
  return answer({ok:true,revision:revision+1});
}

export async function adminOperation(path,db,current,body,reply) {
  if (path==="admin/list") return list(db,current,body,reply);
  if (path==="admin/quota") return change(db,current,body,reply);
  return reply.failure(404,"not_found","操作不存在。");
}
