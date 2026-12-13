import test from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { fixture } from "./fixture.mjs";
import { reserveStorage,storageFor } from "./storage-quota.js";

const email="space@example.invalid";
const proof={kdfSaltHex:"12".repeat(16),kdfIterations:600000,authHashHex:"34".repeat(32)};
const data=n=>new Uint8Array(n).fill(79);
const part=bytes=>"/v2/sync/parts/"+createHash("sha256").update(bytes).digest("hex");
const code=async (res,status,expected)=>{
  assert.equal(res.status,status);
  if(expected) assert.equal((await res.json()).code,expected);
};

async function setup(t,kind,legacy=false) {
  const f=fixture();
  t.after(()=>f.sqlite.close());
  t.mock.method(globalThis,"fetch",f.testSender());
  if(kind==="r2") f.enableR2();
  const login=async()=>{
    f.sqlite.exec("UPDATE email_challenges SET resend=0");
    const {challengeId}=await (await f.api("/v2/auth/code","POST",{email})).json();
    const verified=await f.api("/v2/auth/verify","POST",{email,challengeId,code:f.inbox.at(-1).code});
    const {accessToken}=await verified.json();
    await code(await f.api("/v2/vaults/access","POST",{...proof,bind:true},accessToken),200);
    return accessToken;
  };
  const token=legacy ? (await (await f.seedLegacy({email,...proof})).json()).accessToken : await login();
  const uid=f.sqlite.prepare("SELECT id FROM users WHERE email=?").get(email).id;
  const quota=bytes=>f.sqlite.prepare("UPDATE storage_policy SET default_bytes=?").run(bytes);
  const usage=()=>storageFor(f.db,uid);
  const holds=()=>f.sqlite.prepare("SELECT count(*) n FROM storage_reservations").get().n;
  const put=(bytes,other=token)=>f.api(part(bytes),"PUT",bytes,other);
  return {...f,token,uid,quota,usage,holds,put,login};
}

for (const kind of ["d1","r2"]) {
  test(kind+" counts unique encrypted bytes, not retries, and permits restore above a lowered limit",async t=>{
    const f=await setup(t,kind);
    const bytes=data(42);
    f.quota(42);
    await code(await f.put(bytes),200);
    await code(await f.put(bytes),200);
    await code(await f.put(data(1)),507,"quota_exceeded");
    assert.deepEqual(await f.usage(),{usedBytes:42,limitBytes:42});
    const overview=await (await f.api("/v2/devices","GET",undefined,f.token)).json();
    assert.equal(overview.usage.totalBytes,42);
    assert.equal(overview.usage.limitBytes,42);
    f.quota(0);
    await code(await f.put(bytes),200);
    const restored=await f.api(part(bytes),"GET",undefined,f.token);
    assert.deepEqual(new Uint8Array(await restored.arrayBuffer()),bytes);
    await code(await f.put(data(5)),507);
    f.sqlite.prepare("INSERT INTO storage_overrides(user_id,limit_bytes) VALUES(?,47)").run(f.uid);
    await code(await f.put(data(5)),200);
    assert.equal((await f.usage()).usedBytes,47);
    assert.equal(f.holds(),0);
    if (kind==="r2") assert.equal(f.objects.size,2);
  });
  test(kind+" enforces quota on catalog and manifest without advancing a snapshot",async t=>{
    const f=await setup(t,kind);
    const headers={"x-stealth-base-revision":"0"};
    const catalog=()=>f.api("/v2/sync/catalog","PUT",data(8),f.token,headers);
    f.quota(7);
    await code(await catalog(),507);
    assert.equal(f.sqlite.prepare("SELECT count(*) n FROM snapshot_stages").get().n,0);
    f.quota(12);
    const stage=(await catalog()).headers.get("x-stealth-stage");
    assert.ok(stage);
    const manifest=n=>f.api("/v2/sync/manifest","PUT",data(n),f.token,{...headers,"x-stealth-stage":stage});
    await code(await manifest(5),507);
    assert.equal((await f.usage()).usedBytes,8);
    assert.equal(f.sqlite.prepare("SELECT revision FROM users").get().revision,0);
    await code(await manifest(4),200);
    await code(await manifest(4),200);
    await code(await f.api("/v2/sync/commit","POST",{stage,baseRevision:0,revision:1,partCount:0},f.token),200);
    f.quota(1);
    f.sqlite.exec("UPDATE sync_objects SET updated_at=0");
    await code(await f.put(data(1)),507);
    assert.equal((await f.usage()).usedBytes,12);
    assert.deepEqual(new Uint8Array(await (await f.api("/v2/sync/manifest","GET",undefined,f.token)).arrayBuffer()),data(4));
  });
  test(kind+" discarded uploads expire without deleting committed objects",async t=>{
    const f=await setup(t,kind);
    f.quota(9);
    await code(await f.put(data(8)),200);
    await code(await f.put(data(9)),507);
    f.sqlite.exec("UPDATE sync_objects SET updated_at=0");
    await code(await f.put(data(9)),200);
    assert.equal((await f.usage()).usedBytes,9);
    if (kind==="r2") assert.equal(f.objects.size,1);
  });
  test(kind+" concurrent devices share one budget including other in-flight writes",async t=>{
    const f=await setup(t,kind);
    const other=await f.login();
    f.quota(10);
    const responses=await Promise.all([f.put(data(9)),f.put(data(7),other)]);
    assert.deepEqual(responses.map(r=>r.status).sort(),[200,507]);
    const expected=responses[0].status===200?9:7;
    assert.equal((await f.usage()).usedBytes,expected);
    assert.equal(f.holds(),0);
    if (kind==="r2") assert.equal(f.objects.size,1);
  });
  test(kind+" V1 replacements spend only growth, honor measured length, and keep delete available",async t=>{
    const f=await setup(t,kind,true),path="/v1/sync/blobs/media.svault";
    const put=n=>f.api(path,"PUT",data(n),f.token,{"content-length":"1"});
    f.quota(10);
    await code(await put(9),200);
    await code(await put(11),507);
    await code(await put(10),200);
    f.quota(0);
    await code(await put(7),200);
    await code(await put(8),507);
    assert.deepEqual(new Uint8Array(await (await f.api(path,"GET",undefined,f.token)).arrayBuffer()),data(7));
    await code(await f.api(path,"DELETE",undefined,f.token),204);
    assert.equal((await f.usage()).usedBytes,0);
    assert.equal(f.holds(),0);
  });
}

test("a paused R2 write holds its place and a failed write releases the reservation",async t=>{
  const f=await setup(t,"r2");
  f.quota(20);
  const bucket=f.env.SYNC_R2;
  const normal=bucket.put;
  let release,entered;
  const wait=new Promise(resolve=>{release=resolve;});
  const started=new Promise(resolve=>{entered=resolve;});
  bucket.put=async(...args)=>{entered();await wait;return normal(...args);};
  const pending=f.put(data(18));
  await started;
  assert.equal(f.holds(),1);
  await code(await f.put(data(3)),507);
  await code(await f.put(data(18)),503,"storage_busy");
  release();
  await code(await pending,200);
  bucket.put=async()=>{throw new Error("test outage");};
  t.mock.method(console,"error",()=>{});
  await code(await f.put(data(1)),500);
  assert.equal(f.holds(),0);
  bucket.put=normal;
  await code(await f.put(data(2)),200);
  assert.equal((await f.usage()).usedBytes,20);
});

test("R2 write without a D1 index rolls back only new ciphertext and releases its growth",async t=>{
  const f=await setup(t,"r2");
  f.quota(11);
  await code(await f.put(data(4)),200);
  f.sqlite.exec("CREATE TRIGGER no_metadata BEFORE INSERT ON sync_objects BEGIN SELECT RAISE(ABORT, 'fixture'); END");
  t.mock.method(console,"error",()=>{});
  await code(await f.put(data(7)),500);
  assert.equal(f.holds(),0);
  assert.equal(f.objects.size,1);
  assert.equal((await f.usage()).usedBytes,4);
  assert.deepEqual(new Uint8Array(await (await f.api(part(data(4)),"GET",undefined,f.token)).arrayBuffer()),data(4));
  f.sqlite.exec("DROP TRIGGER no_metadata");
  await code(await f.put(data(7)),200);
});

test("an expired lease cannot overwrite a new upload or release its space",async t=>{
  const f=await setup(t,"d1");
  const first=await reserveStorage(f.db,f.uid,"key",8);
  f.sqlite.exec("UPDATE storage_reservations SET expires_at=0");
  const next=await reserveStorage(f.db,f.uid,"key",3);
  await assert.rejects(first.commit([first.metadata("old",0,"r2",1)]));
  await first.cancel();
  assert.equal(f.holds(),1);
  await next.commit([next.metadata("new",0,"r2",2)]);
  assert.equal((await f.usage()).usedBytes,3);
  assert.equal(f.holds(),0);
});
