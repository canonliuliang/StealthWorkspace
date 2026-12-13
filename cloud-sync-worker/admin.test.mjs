import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import worker from "./worker.js";
import { fixture } from "./fixture.mjs";

const origin="https://id.stealthworkspace.win";
const headers={"content-type":"application/json","sec-fetch-site":"same-origin","x-stealth-web":"1",origin};
const ownerEmail="owner@example.invalid";
const sampleEmail="ordinary@example.invalid";
const MB=1000000;
const policy={scope:"default",limitBytes:200*MB,revision:0};

function setup(t) {
  const f=fixture();
  t.after(()=>f.sqlite.close());
  t.mock.method(globalThis,"fetch",f.testSender());
  const web=(path,body,session={},extra={},host=origin)=>worker.fetch(new Request(host+"/account/api/"+path,{
    method:body?"POST":"GET",body:body?JSON.stringify(body):undefined,
    headers:{...headers,origin:host,...session,...extra}
  }),f.env);
  const page=(path,session={},host=origin)=>worker.fetch(new Request(host+path,{headers:session}),f.env);
  const login=async email=>{
    f.sqlite.exec("UPDATE email_challenges SET resend=0");
    const result=await web("code",{email});
    assert.equal(result.status,202);
    const {challengeId}=await result.json();
    const verified=await web("verify",{email,challengeId,code:f.inbox.at(-1).code});
    assert.equal(verified.status,200);
    const cookie=verified.headers.get("set-cookie").split(";")[0];
    return {cookie,"x-stealth-session":cookie.split(".")[1]};
  };
  const assign=()=>f.sqlite.prepare(
    "INSERT INTO service_admins(user_id) SELECT id FROM users WHERE email=?").run(ownerEmail);
  return {...f,web,page,login,assign};
}

test("a verified owner role is never inferred from signup, the mailbox or desktop access",async t=>{
  const f=setup(t);
  const owner=await f.login(ownerEmail);
  const member=await f.login(sampleEmail);
  const overview=async (who,host)=> (await f.web("overview",undefined,who,{},host)).json();
  assert.equal((await overview(owner)).admin,undefined);
  assert.equal((await f.page("/admin")).headers.get("location"),"/?admin");
  assert.equal((await f.page("/admin",owner)).headers.get("location"),"/");
  assert.equal((await f.web("admin/list",{})).status,401);
  assert.equal((await f.web("admin/quota",policy,owner)).status,403);
  f.assign();
  assert.equal((await overview(owner)).admin,true);
  assert.equal((await overview(member)).admin,undefined);
  assert.deepEqual((await overview(member)).quota,{usedBytes:0,limitBytes:100*MB});
  assert.equal((await f.page("/admin",member)).status,302);
  const admin=await f.page("/admin",owner);
  assert.equal(admin.status,200);
  assert.match(admin.headers.get("cache-control"),/no-store/);
  assert.match(admin.headers.get("content-security-policy"),/frame-ancestors 'none'/);
  assert.doesNotMatch(await admin.text(),/owner@|ordinary@|<script>|style="/);
  const client=await (await f.page("/account/admin.js")).text();
  assert.doesNotThrow(()=>new Function(client));
  assert.doesNotMatch(client,/innerHTML|document\.cookie|localStorage|sessionStorage|accessToken|\/v[12]\//);
  for (const host of ["https://sync.stealthworkspace.win","https://id.stealthworkspace.win.example.invalid",
    "https://stealth-cloud-sync.canonliuliang-cloud.workers.dev"]) {
    assert.equal((await f.page("/admin",owner,host)).status,404);
    assert.equal((await overview(owner,host)).admin,undefined);
    assert.equal((await f.web("admin/list",{},owner,{},host)).status,403);
  }
  for (const [op,body] of [["list",{}],["quota",policy]]) {
    const path="admin/"+op;
    assert.equal((await f.web(path,body,member)).status,403);
    assert.equal((await f.web(path,undefined,owner)).status,404);
    for(const extra of [{origin:"null"},{"sec-fetch-site":"same-site"},{authorization:"Bearer invalid"},{"x-stealth-web":""}])
      assert.equal((await f.web(path,body,owner,extra)).status,403);
    assert.equal((await f.web(path,body,owner,{"x-stealth-session":member["x-stealth-session"]})).status,409);
    assert.equal((await f.web(path,body,owner,{"content-type":"text/plain"})).status,415);
  }
  f.sqlite.exec("DELETE FROM service_admins");
  assert.equal((await f.web("admin/list",{},owner)).status,403);
  f.assign();
  assert.equal((await f.web("logout",{},owner)).status,200);
  assert.equal((await f.web("admin/quota",policy,owner)).status,401);
  assert.equal(f.sqlite.prepare("SELECT COUNT(*) n FROM storage_changes").get().n,0);
});

test("the desktop owner can discover the fixed admin link but cannot call the web API",async t=>{
  const f=setup(t);
  const owner=await f.login(ownerEmail);
  f.assign();
  for (const email of [ownerEmail,sampleEmail]) {
    f.sqlite.exec("UPDATE email_challenges SET resend=0");
    const {challengeId}=await (await f.api("/v2/auth/code","POST",{email})).json();
    const {accessToken}=await (await f.api("/v2/auth/verify","POST",{email,challengeId,code:f.inbox.at(-1).code})).json();
    const details=await (await f.api("/v2/devices","GET",undefined,accessToken)).json();
    assert.equal(details.admin,email===ownerEmail?true:undefined);
    assert.equal(details.usage.limitBytes,100*MB);
    assert.equal((await f.web("admin/list",{},owner,{authorization:"Bearer "+accessToken})).status,403);
    assert.equal((await f.web("admin/quota",policy,{authorization:"Bearer "+accessToken})).status,403);
  }
});

test("default and per-user quotas, reset, audit, pagination and schema reapplication preserve data",async t=>{
  const f=setup(t);
  const owner=await f.login(ownerEmail),member=await f.login(sampleEmail);
  f.assign();
  const list=async (input={})=>{
    const r=await f.web("admin/list",input,owner);
    assert.equal(r.status,200);
    return r.json();
  };
  const change=async (input,status=200)=>{
    const r=await f.web("admin/quota",input,owner);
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
  assert.equal(await usage(owner),200*MB);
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
  const owner=await f.login(ownerEmail);
  f.assign();
  const change=async input=>(await f.web("admin/quota",input,owner)).status;
  const response=await f.web("admin/list",{},owner);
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
  f.sqlite.exec("UPDATE sessions SET created_at=unixepoch()-901");
  const denied=await f.web("admin/quota",{...policy,revision:1},owner);
  assert.equal(denied.status,403);
  assert.equal((await denied.json()).code,"reauth");
  assert.deepEqual(state(),before);
  assert.equal((await f.web("admin/list",{},owner)).status,200);
});
