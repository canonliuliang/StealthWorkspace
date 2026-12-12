import assert from "node:assert/strict";
import test from "node:test";
import { fixture } from "./fixture.mjs";

const email = "STEALTH@example.invalid";
const proof = { kdfSaltHex:"ab".repeat(16), kdfIterations:600000, authHashHex:"cd".repeat(32) };
const sha = async data => Buffer.from(await crypto.subtle.digest("SHA-256",data)).toString("hex");
function setup(t) {
  const f = fixture();
  t.after(()=>f.sqlite.close());
  return f;
}
async function code(f) {
  f.sqlite.exec("UPDATE email_challenges SET resend=0");
  const res = await f.api("/v2/auth/code","POST",{email});
  assert.equal(res.status,202);
  const data = await res.json();
  const message = f.inbox.at(-1);
  assert.ok(!JSON.stringify(data).includes(message.code));
  assert.equal(message.to, email.toLowerCase());
  return {challengeId:data.challengeId, code:message.code, email};
}
async function login(f,name) {
  const res = await f.api("/v2/auth/verify","POST",{ ...await code(f), deviceId:name.padEnd(12,"0"), deviceName:name });
  assert.equal(res.status,200);
  return res.json();
}
function bind(f,token,first=false) {
  return f.api("/v2/vaults/access","POST",{...proof,bind:first},token);
}
test("mail delivery is required, throttled and one-time even with concurrent verification",async t=>{
  const f=setup(t);
  assert.equal((await f.api("/v2/auth/code","POST",{email})).status,503);
  t.mock.method(globalThis,"fetch",f.testSender());
  const first = await code(f);
  assert.equal((await f.api("/v2/auth/code","POST",{email})).status,429);
  const second = await code(f);
  const verify = v => f.api("/v2/auth/verify","POST",v);
  assert.equal((await verify(first)).status,400);
  const wrong = second.code === "000000" ? "999999" : "000000";
  for(let i=0;i<5;i++) assert.equal((await verify({...second,code:wrong})).status,400);
  assert.equal((await verify(second)).status,400);
  const expired = await code(f);
  f.sqlite.exec("UPDATE email_challenges SET expires=0");
  assert.equal((await verify(expired)).status,400);
  const last = await code(f);
  const results = await Promise.all([verify(last),verify(last)]);
  assert.deepEqual(results.map(r=>r.status).sort(),[200,400]);
  assert.equal((await f.api("/v2/auth/code","POST",{email})).status,429);
  assert.equal(f.sqlite.prepare("SELECT count(*) AS n FROM users").get().n,1);
});
test("a verified email does not authorize vault reads, legacy downgrade, or overwriting an occupied slot",async t=>{
  const f=setup(t); t.mock.method(globalThis,"fetch",f.testSender());
  const a = await login(f,"home");
  assert.equal(a.bound,false);
  assert.equal((await f.api("/v2/devices","GET",undefined,a.accessToken)).status,200);
  for (const root of ["v1","v2"]) {
    assert.ok([401,403].includes((await f.api("/"+root+"/sync/manifest","GET",undefined,a.accessToken)).status));
  }
  assert.equal((await bind(f,a.accessToken)).status,403);
  assert.equal((await bind(f,a.accessToken,true)).status,200);
  assert.equal((await f.api("/v1/auth/login","POST",{email,...proof})).status,401);
  const b=await login(f,"office");
  assert.equal(b.bound,true);
  assert.equal((await f.api("/v2/vaults/access","POST",{...proof,authHashHex:"ef".repeat(32),bind:true},b.accessToken)).status,403);
  assert.equal((await bind(f,b.accessToken)).status,200);
  assert.equal((await f.api("/v2/devices/current","PATCH",{deviceName:"电脑 B"},b.accessToken)).status,200);
  const details=await (await f.api("/v2/devices","GET",undefined,a.accessToken)).json();
  assert.equal(details.devices[1].deviceName,"电脑 B");
  assert.deepEqual(details.events.map(e=>e.kind),["rename","login","bind","login"]);
  assert.equal((await f.api("/v2/devices/"+b.sessionId,"DELETE",undefined,a.accessToken)).status,200);
  assert.equal((await f.api("/v2/devices","GET",undefined,b.accessToken)).status,401);
});
test("a legacy user must prove both factors before migration, then can read old D1 data with R2 enabled",async t=>{
  const f=setup(t);
  assert.equal((await f.api("/v1/auth/register","POST",{email,...proof})).status,426);
  const v1 = await (await f.seedLegacy({email,...proof,kdfSaltHex:proof.kdfSaltHex.toUpperCase()})).json();
  const old = new Uint8Array([2,3,4]);
  assert.equal((await f.api("/v1/sync/blobs/abc.svault","PUT",old,v1.accessToken)).status,200);
  t.mock.method(globalThis,"fetch",f.testSender()); f.enableR2();
  const a=await login(f,"home");
  assert.equal(a.needsMigration,true);
  assert.equal((await f.api("/v2/devices","GET",undefined,a.accessToken)).status,403);
  assert.equal((await f.api("/v1/auth/me","GET",undefined,v1.accessToken)).status,200);
  const visible = await (await f.api("/v1/auth/sessions","GET",undefined,v1.accessToken)).json();
  assert.equal(visible.devices.length,1);
  const migrate=await bind(f,a.accessToken);
  assert.equal(migrate.status,200);
  const token=(await migrate.json()).accessToken;
  assert.ok(token);
  for(const expired of [v1.accessToken,a.accessToken])
    assert.equal((await f.api("/v1/auth/me","GET",undefined,expired)).status,401);
  const read=await f.api("/v2/sync/blobs/abc.svault","GET",undefined,token);
  assert.deepEqual(new Uint8Array(await read.arrayBuffer()),old);
  assert.equal((await f.api("/v1/auth/login","POST",{email,...proof})).status,401);
});
async function stage(f,token,base,data){
  const headers={"x-stealth-base-revision":String(base)};
  const catalog=await f.api("/v2/sync/catalog","PUT",data,token,headers);
  assert.equal(catalog.status,200);
  const id=catalog.headers.get("x-stealth-stage");
  assert.ok(id);
  const manifest=await f.api("/v2/sync/manifest","PUT",data,token,{...headers,"x-stealth-stage":id});
  assert.equal(manifest.status,200);
  return {stage:id,baseRevision:base,revision:base+1,partCount:0};
}
for(const kind of ["d1","r2"]) test(kind+" staged sync survives concurrent writers, rotation interruption and revoked writers",async t=>{
  const f=setup(t); t.mock.method(globalThis,"fetch",f.testSender());
  if(kind==="r2") f.enableR2();
  const a=(await login(f,"home")).accessToken;
  assert.equal((await bind(f,a,true)).status,200);
  const b=(await login(f,"office")).accessToken;
  assert.equal((await bind(f,b)).status,200);
  const original=new Uint8Array([2,4,5]);
  const later=new Uint8Array([3,6,7]);
  const commit=(token,input)=>f.api("/v2/sync/commit","POST",input,token);
  const first=await stage(f,a,0,original);
  const stale=await stage(f,b,0,later);
  assert.equal((await commit(a,first)).status,200);
  assert.equal((await commit(b,stale)).status,409);
  const rotating=await stage(f,a,1,later);
  const rotate={...proof,authHashHex:"12".repeat(32),kdfSaltHex:"34".repeat(16),currentAuthHashHex:proof.authHashHex};
  const check=async expected=>{
    for(const name of ["catalog","manifest"]){
      const read=await f.api("/v2/sync/"+name,"GET",undefined,a);
      assert.equal(read.status,200);
      assert.deepEqual(new Uint8Array(await read.arrayBuffer()),expected);
    }
  };
  await check(original);
  assert.equal((await commit(a,{...rotating,rotate:{...rotate,currentAuthHashHex:"ab".repeat(32)}})).status,403);
  await check(original);
  assert.equal((await commit(a,{...rotating,rotate})).status,200);
  await check(later);
  assert.equal((await commit(b,stale)).status,401);
});
test("R2 accepts files over 25 MiB as independently verified resumable parts and fails closed on lost binding",async t=>{
  const f=setup(t); t.mock.method(globalThis,"fetch",f.testSender()); f.enableR2();
  const a=(await login(f,"home")).accessToken;
  await bind(f,a,true);
  for(let i=0;i<4;i++) {
    const chunk=new Uint8Array(8*1024*1024).fill(i);
    const path="/v2/sync/parts/"+await sha(chunk);
    assert.equal((await f.api(path,"PUT",new Uint8Array([9]),a)).status,400);
    assert.equal((await f.api(path,"PUT",chunk,a)).status,200);
    assert.equal((await f.api(path,"HEAD",undefined,a)).status,200);
    assert.equal((await f.api(path,"PUT",chunk,a)).status,200);
    assert.equal(await sha(await (await f.api(path,"GET",undefined,a)).arrayBuffer()),path.split("/").at(-1));
    if (i===3) {
      assert.equal(f.objects.size,4);
      delete f.env.SYNC_R2;
      assert.equal((await f.api(path,"GET",undefined,a)).status,503);
    }
  }
});

for(const kind of ["d1","r2"]) test(kind+" staged manifests require all parts and retain the preceding snapshot",async t=>{
  const f=setup(t); t.mock.method(globalThis,"fetch",f.testSender());
  if(kind==="r2") f.enableR2();
  const user=await login(f,"machine"), token=user.accessToken;
  await bind(f,token,true);
  const send=(path,data,method="POST")=>f.api("/v2/sync/"+path,method,data,token);
  const data=Uint8Array.of(17,7,9), hash=await sha(data);
  const a=await stage(f,token,0,data);
  a.partCount=1;
  const index=()=>send("index",{stage:a.stage,parts:[hash]});
  assert.equal((await index()).status,409);
  assert.equal((await send("commit",a)).status,409);
  assert.equal((await send("parts/"+hash,data,"PUT")).status,200);
  assert.equal((await index()).status,200);
  assert.equal((await index()).status,200);
  assert.equal((await send("commit",a)).status,200);
  assert.equal((await send("commit",a)).status,409);
  const stale=await stage(f,token,1,Uint8Array.of(1));
  const b=await stage(f,token,1,Uint8Array.of(2));
  f.sqlite.exec("UPDATE sync_objects SET updated_at=1");
  f.sqlite.prepare("UPDATE snapshot_stages SET started_at=1 WHERE id=?").run(stale.stage);
  assert.equal((await send("commit",b)).status,200);
  const has=id=>!!f.sqlite.prepare("SELECT 1 FROM sync_objects WHERE object_key=?").get("sync-v2/"+id+"/catalog");
  assert.equal(has(stale.stage),false);
  assert.equal(has(a.stage),true);
  assert.equal(has(b.stage),true);
  assert.equal((await send("parts/"+hash,undefined,"HEAD")).status,200);
  const c=await stage(f,token,2,Uint8Array.of(3));
  assert.equal((await send("commit",c)).status,200);
  assert.equal(has(a.stage),false);
  assert.equal(has(b.stage),true);
  assert.equal(has(c.stage),true);
  assert.equal((await send("parts/"+hash,undefined,"HEAD")).status,404);
  assert.equal(f.sqlite.prepare("SELECT count(*) AS n FROM sync_objects").get().n,4);
  if(kind==="r2") assert.equal(f.objects.size,4);
});
test("inaccessible R2 storage cannot publish an incomplete revision",async t=>{
  const f=setup(t); t.mock.method(globalThis,"fetch",f.testSender()); f.enableR2();
  const token=(await login(f,"machine")).accessToken;
  await bind(f,token,true);
  const first=await stage(f,token,0,Uint8Array.of(2));
  const storage=f.env.SYNC_R2;
  delete f.env.SYNC_R2;
  assert.equal((await f.api("/v2/sync/commit","POST",first,token)).status,409);
  assert.equal(f.sqlite.prepare("SELECT revision FROM users").get().revision,0);
  f.env.SYNC_R2=storage;
  assert.equal((await f.api("/v2/sync/commit","POST",first,token)).status,200);
});
