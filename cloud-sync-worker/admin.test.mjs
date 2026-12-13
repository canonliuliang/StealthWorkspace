import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import worker from "./worker.js";
import { fixture } from "./fixture.mjs";
import { publicRecord } from "./ops/admin-public-key.mjs";
import { adminClient } from "./admin-client.js";

const origin="https://id.stealthworkspace.win";
const headers={"content-type":"application/json","sec-fetch-site":"same-origin","x-stealth-web":"1",origin};
const ownerEmail="owner@example.invalid";
const sampleEmail="ordinary@example.invalid";
const MB=1000000;
const policy={scope:"default",limitBytes:200*MB,revision:0};

const portal="https://admin.stealthworkspace.win";
const secret="synthetic-unrelated-passphrase";
const digits="025319";
const enrollment=publicRecord(secret,digits);
const clientProof=new Function("return ("+adminClient.match(/async function adminProof[\s\S]*?\n  \}/)[0]+")")();

function setup(t) {
  const f=fixture();
  t.after(()=>f.sqlite.close());
  const send=f.testSender(),tokens=new Map();
  const issue=(host,action)=>{
    const value=crypto.randomUUID();
    tokens.set(value,{hostname:new URL(host).hostname,action});
    return value;
  };
  f.env.TURNSTILE_SITE_KEY="synthetic_widget";
  f.env.TURNSTILE_SECRET_KEY=crypto.randomUUID();
  t.mock.method(globalThis,"fetch",async(url,init)=>{
    if (url!=="https://challenges.cloudflare.com/turnstile/v0/siteverify") return send(url,init);
    const token=init.body.get("response"),result=tokens.get(token);
    tokens.delete(token);
    return Response.json({success:!!result,...result});
  });
  const web=(path,body,session={},extra={},host=origin)=>worker.fetch(new Request(host+"/account/api/"+path,{
    method:body?"POST":"GET",body:body?JSON.stringify(body):undefined,
    headers:{...headers,origin:host,...session,...extra}
  }),f.env);
  const page=(path,session={},host=origin)=>worker.fetch(new Request(host+path,{headers:session}),f.env);
  const login=async email=>{
    f.sqlite.exec("UPDATE email_challenges SET resend=0");
    const result=await web("code",{email,verification:issue(origin,"stealth_web")});
    assert.equal(result.status,202);
    const {challengeId}=await result.json();
    const verified=await web("verify",{email,challengeId,code:f.inbox.at(-1).code});
    assert.equal(verified.status,200);
    const cookie=verified.headers.get("set-cookie").split(";")[0];
    return {cookie,"x-stealth-session":cookie.split(".")[1]};
  };
  const assign=()=>f.sqlite.prepare(
    "INSERT INTO admin_owners(slot,user_id,salt,verify_key) SELECT 1,id,?,? FROM users WHERE email=?")
    .run(enrollment.salt,enrollment.verify_key,ownerEmail);
  const admin=(path,body={},session={},extra={},host=portal)=>worker.fetch(new Request(host+"/"+path,{
    method:"POST",body:JSON.stringify(body),headers:{origin:host,"sec-fetch-site":"same-origin",
      "x-stealth-admin":"1","content-type":"application/json",...session,...extra}
  }),f.env);
  const start=(extra={})=>admin("auth/begin",{verification:issue(portal,"stealth_admin")},{},extra);
  const begin=async(extra={})=>{
    const result=await start(extra);
    assert.equal(result.status,200);
    const cookie=result.headers.get("set-cookie").split(";")[0];
    return {cookie,...await result.json()};
  };
  const verify=async(c,pass=secret,pin=digits,extra={})=>{
    const signature=await clientProof(pass,pin,c.salt,c.challenge);
    return admin("auth/verify",{signature,challenge:c.challenge},{cookie:c.cookie},extra);
  };
  const unlock=async()=>{
    const res=await verify(await begin());
    assert.equal(res.status,200);
    const item=res.headers.getSetCookie().find(c=>c.startsWith("__Host-stealth-admin="));
    assert.match(item,/Path=\/; HttpOnly; Secure; SameSite=Strict; Max-Age=900/);
    return {cookie:item.split(";")[0],"x-stealth-session":(await res.json()).session};
  };
  return {...f,web,page,login,assign,admin,begin,verify,unlock,start,issue};
}

test("personal site, sync host and worker alias have no administrator UI, endpoints or grants",async t=>{
  const f=setup(t);
  const owner=await f.login(ownerEmail),member=await f.login(sampleEmail);
  f.assign();
  assert.equal(f.sqlite.prepare("SELECT count(*) n FROM service_admins").get().n,0);
  assert.equal((await (await f.web("overview",undefined,owner)).json()).admin,undefined);
  const overview=await (await f.web("overview",undefined,member)).json();
  assert.deepEqual(overview.quota,{usedBytes:0,limitBytes:100*MB});
  assert.equal(overview.admin,undefined);
  const authorized=await f.unlock();
  for (const host of [origin,"https://sync.stealthworkspace.win","https://admin.stealthworkspace.win.example.invalid",
    "https://stealth-cloud-sync.canonliuliang-cloud.workers.dev"]) {
    for(const asset of ["/admin","/admin/","/account/admin.js","/account/admin.css"])
      assert.equal((await f.page(asset,owner,host)).status,404);
    assert.doesNotMatch(await (await f.page("/",owner,host)).text(),/管理后台|\/admin/);
    assert.equal((await f.web("admin/list",{},owner,{},host)).status,404);
    assert.equal((await f.web("admin/quota",policy,owner,{},host)).status,404);
    assert.notEqual((await f.admin("admin/list",{},authorized,{},host)).status,200);
  }
  for (const who of [member,owner,{},{"x-stealth-session":authorized["x-stealth-session"]},{cookie:authorized.cookie}])
    assert.equal((await f.admin("admin/list",{},who)).status,401);
  for (const path of ["/health","/account","/account/app.js","/account/check/desktop","/v2/devices","/v1/sync/overview","/account/api/overview"])
    assert.equal((await f.page(path,authorized,portal)).status,404);
  for (const path of ["v2/auth/code","account/api/code","v1/auth/register","v1/auth/login","account/api/verify"])
    assert.equal((await f.admin(path,{email:sampleEmail},authorized)).status,404);
  assert.equal(f.inbox.length,2);
  for (const extra of [{origin:"null"},{origin},{"x-stealth-web":"1"},{"sec-fetch-site":"same-site"},{authorization:"Bearer invalid"},{"x-stealth-admin":""}])
    assert.equal((await f.admin("admin/quota",policy,authorized,extra)).status,403);
  assert.equal((await f.admin("admin/list",{},authorized,{"content-type":"text/plain"})).status,415);
  assert.equal(f.sqlite.prepare("SELECT COUNT(*) n FROM storage_changes").get().n,0);
});

test("dedicated portal checks both passwords with no email, cookie sharing or stored login",async t=>{
  const f=setup(t);
  const personal=await f.login(ownerEmail);
  assert.equal((await f.start()).status,503);
  f.assign();
  delete f.env.RESEND_API_KEY;
  delete f.env.MAIL_FROM;
  const page=await f.page("/",{},portal);
  assert.equal(page.status,200);
  assert.match(page.headers.get("content-security-policy"),/frame-ancestors 'none'/);
  assert.match(page.headers.get("cache-control"),/no-store/);
  const html=await page.text();
  assert.match(html,/第一道密码/);
  assert.match(html,/第二道密码/);
  assert.equal((html.match(/type="password"/g)||[]).length,2);
  assert.doesNotMatch(html,/owner@|ordinary@|<script>|style="|验证码|type="email"/);
  const client=await (await f.page("/account/admin.js",{},portal)).text();
  assert.doesNotThrow(()=>new Function(client));
  assert.doesNotMatch(client,/innerHTML|document\.cookie|localStorage|sessionStorage|accessToken|\/v[12]\/|验证码/);
  assert.match(await (await f.page("/account/check/web",{},portal)).text(),/stealth_admin/);
  assert.equal((await f.admin("auth/begin",{verification:""})).status,403);
  assert.equal((await f.admin("auth/begin",{verification:f.issue(origin,"stealth_admin")})).status,403);
  assert.equal((await f.admin("auth/begin",{verification:f.issue(portal,"stealth_web")})).status,403);
  const first=await f.verify(await f.begin(),"other-synthetic-value");
  const second=await f.verify(await f.begin(),secret,"025318");
  assert.equal(first.status,403);
  assert.equal(second.status,403);
  assert.deepEqual(await first.json(),await second.json());
  const session=await f.unlock();
  assert.equal((await f.admin("admin/list",{},session)).status,200);
  assert.equal((await f.admin("auth/logout",{},session)).status,200);
  assert.equal((await f.admin("admin/list",{},session)).status,401);
  assert.equal((await (await f.web("overview",undefined,personal)).json()).signedIn,true);
  assert.equal(f.inbox.length,1);
  assert.equal(f.sqlite.prepare("SELECT count(*) n FROM sessions").get().n,1);
  delete f.env.TURNSTILE_SECRET_KEY;
  assert.equal((await f.start()).status,503);
});

test("one browser, one signature, one challenge, no replay on failure or success",async t=>{
  const f=setup(t);
  await f.login(ownerEmail);
  f.assign();
  const a=await f.begin(),b=await f.begin();
  const sig=await clientProof(secret,digits,a.salt,a.challenge);
  const payload={signature:sig,challenge:a.challenge};
  const verify=c=>f.admin("auth/verify",payload,{cookie:c.cookie});
  assert.equal((await verify(b)).status,403);
  const concurrent=await Promise.all([verify(a),verify(a),verify(a)]);
  assert.deepEqual(concurrent.map(r=>r.status).sort(),[200,403,403]);
  assert.equal((await f.admin("auth/verify",{...payload,challenge:b.challenge},{cookie:b.cookie})).status,403);
  assert.equal((await f.verify(b)).status,403);
  const c=await f.begin();
  f.sqlite.exec("UPDATE admin_nonces SET expires_at=unixepoch()-1");
  assert.equal((await f.verify(c)).status,403);
  assert.equal(f.sqlite.prepare("SELECT COUNT(*) n FROM admin_sessions").get().n,1);
  assert.equal(f.sqlite.prepare("SELECT COUNT(*) n FROM admin_trials").get().n,1);
});

test("per-source and global limits reserve failed attempts atomically even for pre-issued challenges",async t=>{
  const f=setup(t);
  const personal=await f.login(ownerEmail);
  f.assign();
  const header=n=>({"cf-connecting-ip":"192.0.2."+n});
  const steps=await Promise.all(Array.from({length:11},(_,n)=>f.begin(header(n<6?1:n))));
  const fail=(a,n)=>f.admin("auth/verify",{signature:"00".repeat(64),challenge:a.challenge},{cookie:a.cookie},header(n));
  const first=await Promise.all(steps.slice(0,6).map(a=>fail(a,1)));
  assert.deepEqual(first.map(r=>r.status).sort(),[403,403,403,403,403,429]);
  assert.equal((await f.start(header(1))).status,429);
  const next=await Promise.all(steps.slice(6).map((a,n)=>fail(a,n+6)));
  assert.deepEqual(next.map(r=>r.status).sort(),[403,403,403,429,429]);
  const blocked=await f.start(header(90));
  assert.equal(blocked.status,429);
  assert.equal(blocked.headers.get("retry-after"),"900");
  assert.equal(f.sqlite.prepare("SELECT count(*) n FROM admin_trials").get().n,8);
  assert.equal((await (await f.web("overview",undefined,personal)).json()).signedIn,true);
  f.sqlite.exec("UPDATE admin_trials SET attempted_at=unixepoch()-901");
  assert.equal((await f.admin("auth/overview",{},await f.unlock())).status,200);
  assert.equal(f.sqlite.prepare("SELECT count(*) n FROM admin_trials").get().n,0);
});

test("role removal, replacing the verifier or expiration invalidates existing sessions",async t=>{
  const f=setup(t);
  await f.login(ownerEmail);
  f.assign();
  const old=await f.unlock();
  f.sqlite.exec("UPDATE admin_sessions SET expires_at=unixepoch()");
  assert.equal((await f.admin("admin/list",{},old)).status,401);
  const session=await f.unlock();
  f.sqlite.exec("UPDATE admin_owners SET verify_key=lower(hex(randomblob(32)))");
  assert.equal((await f.admin("admin/quota",policy,session)).status,401);
  f.sqlite.exec("DELETE FROM admin_owners");
  assert.equal((await f.admin("admin/list",{},session)).status,401);
  assert.equal(f.sqlite.prepare("SELECT COUNT(*) n FROM storage_changes").get().n,0);
});

test("password changes require current proof and new key confirmation, retire all admin sessions, preserve personal login",async t=>{
  const f=setup(t);
  const personal=await f.login(ownerEmail);
  f.assign();
  const current=await f.unlock(),other=await f.unlock();
  const newFirst="changed-fixture-key-431",newPin="023485";
  const change=async (challenge,session=current["x-stealth-session"],old=secret)=>{
    const newSalt=crypto.randomUUID().replaceAll("-","");
    const {newKey,newSignature}=await clientProof(newFirst,newPin,newSalt,challenge.challenge,{session,newSalt,create:true});
    const signature=await clientProof(old,digits,challenge.salt,challenge.challenge,{session,newSalt,newKey});
    return {newSalt,newKey,newSignature,signature,challenge:challenge.challenge};
  };
  const send=(challenge,body,login=current)=>f.admin("auth/change",body,
    {...login,cookie:login.cookie+"; "+challenge.cookie});
  const first=await f.begin();
  const good=await change(first);
  assert.equal((await send(first,good,personal)).status,401);
  assert.equal((await f.admin("auth/verify",{signature:good.signature,challenge:good.challenge},{cookie:first.cookie})).status,403);
  const wrong=await f.begin();
  assert.equal((await send(wrong,await change(wrong,undefined,"incorrect"))).status,403);
  const mismatch=await f.begin();
  assert.equal((await send(mismatch,await change(mismatch),other)).status,403);
  const invalid=await f.begin();
  assert.equal((await send(invalid,{...await change(invalid),newSignature:"00".repeat(64)})).status,403);
  assert.equal((await f.admin("admin/list",{},current)).status,200);
  const last=await f.begin();
  const result=await change(last);
  assert.equal((await send(last,result)).status,200);
  assert.equal((await f.admin("admin/list",{},current)).status,401);
  assert.equal((await f.admin("admin/quota",policy,other)).status,401);
  assert.equal(f.sqlite.prepare("SELECT COUNT(*) n FROM admin_sessions").get().n,0);
  assert.equal(f.sqlite.prepare("SELECT COUNT(*) n FROM admin_nonces").get().n,0);
  assert.equal((await (await f.web("overview",undefined,personal)).json()).signedIn,true);
  f.sqlite.exec("UPDATE admin_trials SET attempted_at=unixepoch()-901;UPDATE send_limits SET window=0");
  assert.equal((await f.verify(await f.begin())).status,403);
  assert.equal((await f.verify(await f.begin(),newFirst,newPin)).status,200);
  assert.equal(f.inbox.length,1);
});

test("the desktop owner can discover the fixed admin link but cannot call the web API",async t=>{
  const f=setup(t);
  const owner=await f.login(ownerEmail);
  f.assign();
  for (const email of [ownerEmail,sampleEmail]) {
    f.sqlite.exec("UPDATE email_challenges SET resend=0");
    const {challengeId}=await (await f.api("/v2/auth/code","POST",{email,verification:f.issue("https://fixture.invalid","stealth_desktop")})).json();
    const {accessToken}=await (await f.api("/v2/auth/verify","POST",{email,challengeId,code:f.inbox.at(-1).code})).json();
    const details=await (await f.api("/v2/devices","GET",undefined,accessToken)).json();
    assert.equal(details.admin,email===ownerEmail?true:undefined);
    assert.equal(details.usage.limitBytes,100*MB);
    assert.equal((await f.admin("admin/list",{},owner,{authorization:"Bearer "+accessToken})).status,403);
    assert.equal((await f.admin("admin/quota",policy,{authorization:"Bearer "+accessToken})).status,403);
  }
});

test("default and per-user quotas, reset, audit, pagination and schema reapplication preserve data",async t=>{
  const f=setup(t);
  const ordinary=await f.login(ownerEmail),member=await f.login(sampleEmail);
  f.assign();
  const owner=await f.unlock();
  const list=async (input={})=>{
    const r=await f.admin("admin/list",input,owner);
    assert.equal(r.status,200);
    return r.json();
  };
  const change=async (input,status=200)=>{
    const r=await f.admin("admin/quota",input,owner);
    assert.equal(r.status,status);
    return r.json();
  };
  const ref=(await list({query:sampleEmail.toUpperCase()})).users[0].ref;
  assert.match(ref,/^[a-f0-9]{12}$/);
  assert.equal((await list({query:ref})).matched,1);
  assert.equal((await list({query:"#"+ref})).matched,1);
  assert.equal((await list({query:"ord"})).matched,0);
  assert.equal((await list({query:"' OR 1=1 --"})).matched,0);
  const initial=await list();
  assert.deepEqual(initial.stats,{users:2,verified:2,linked:0,custom:0,full:0,usedBytes:0,revision:0,defaultBytes:100*MB});
  assert.doesNotMatch(JSON.stringify(initial),/ordinary@|owner@|token|salt|sessionId|snapshot|verifier|object_key|user_id|device_name/i);
  assert.equal(initial.users.filter(x=>x.self).length,1);
  await change({scope:"user",ref,limitBytes:500*MB,revision:0});
  await change({...policy,revision:1});
  f.sqlite.exec(readFileSync(new URL("./schema.sql",import.meta.url),"utf8"));
  const usage=async session=>(await (await f.web("overview",undefined,session)).json()).quota.limitBytes;
  assert.equal(await usage(member),500*MB);
  assert.equal(await usage(ordinary),200*MB);
  const newcomer=await f.login("new@example.invalid");
  assert.equal(await usage(newcomer),200*MB);
  assert.equal((await list({filter:"custom"})).matched,1);
  await change({scope:"user",ref,limitBytes:0,revision:2});
  assert.equal(await usage(member),0);
  assert.equal((await list({filter:"full"})).matched,1);
  await change({scope:"user",ref,limitBytes:null,revision:3});
  assert.equal(await usage(member),200*MB);
  const result=await list();
  assert.equal(result.stats.custom,0);
  assert.ok(result.history.every(e=>e.actor==="我"));
  assert.deepEqual(result.history.map(e=>[e.oldBytes,e.newBytes]),[[0,null],[500*MB,0],[100*MB,200*MB],[null,500*MB]]);
  const seed=f.sqlite.prepare("INSERT INTO users (id,email,kdf_salt,kdf_iterations,server_salt,auth_verifier,created_at,updated_at) VALUES (?,?,'',600000,'','',1,1)");
  for(let i=0;i<22;i++) seed.run(crypto.randomUUID(),i+"@example.invalid");
  const first=await list(),second=await list({page:1});
  assert.equal(first.users.length,20);
  assert.equal(second.users.length,5);
  assert.equal(new Set([...first.users,...second.users].map(u=>u.ref)).size,25);
});

test("quota changes require recent login, validated targets and a matching revision with rollback on failure",async t=>{
  const f=setup(t);
  await f.login(ownerEmail);
  f.assign();
  const owner=await f.unlock();
  const change=async input=>(await f.admin("admin/quota",input,owner)).status;
  const response=await f.admin("admin/list",{},owner);
  const ref=(await response.json()).users[0].ref;
  for (const body of [{scope:"user"},{scope:"bad"},{revision:"0"},{ref},{user_id:ownerEmail},
    {scope:"user",ref:"not-real"},{limitBytes:null},{limitBytes:-MB},{limitBytes:1.5},{limitBytes:"0"},
    {limitBytes:true},{limitBytes:1234},{limitBytes:1e19}]) assert.equal(await change({...policy,...body}),400);
  assert.equal(await change({...policy,scope:"user",ref:ref==="000000000000"?"111111111111":"000000000000"}),409);
  const results=await Promise.all([change(policy),change({...policy,limitBytes:50*MB})]);
  assert.deepEqual(results.sort(),[200,409]);
  const state=()=>({...f.sqlite.prepare("SELECT revision,default_bytes,(SELECT count(*) FROM storage_changes) AS n FROM storage_policy").get()});
  const before=state();
  assert.equal(before.revision,1);
  assert.equal(before.n,1);
  f.sqlite.exec("CREATE TRIGGER fail_quota BEFORE INSERT ON storage_overrides BEGIN SELECT RAISE(ABORT, 'fixture'); END");
  t.mock.method(console,"error",()=>{});
  assert.equal(await change({...policy,scope:"user",ref,revision:1}),500);
  assert.deepEqual(state(),before);
  f.sqlite.exec("UPDATE admin_sessions SET created_at=unixepoch()-901");
  const denied=await f.admin("admin/quota",{...policy,revision:1},owner);
  assert.equal(denied.status,403);
  assert.equal((await denied.json()).code,"reauth");
  assert.deepEqual(state(),before);
  assert.equal((await f.admin("admin/list",{},owner)).status,200);
});
