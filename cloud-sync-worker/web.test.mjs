import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { fixture } from "./fixture.mjs";

const origin = "https://fixture.invalid";
const address = "mobile@example.invalid";
const proof = { kdfSaltHex:"ab".repeat(16), kdfIterations:600000, authHashHex:"cd".repeat(32) };
const headers = { origin, "x-stealth-web":"1", "sec-fetch-site":"same-origin",
  "content-type":"application/json", "user-agent":"Mozilla/5.0 (iPhone) Version/18.0 Mobile Safari/604.1" };

function setup(t) {
  const f = fixture();
  t.after(() => f.sqlite.close());
  t.mock.method(globalThis,"fetch",f.testSender());
  f.web = (path, body, session={}, extra={}) =>
    f.api("/account/api/"+path, body===undefined?"GET":"POST", body, undefined, {
      ...headers,...(session.cookie ? {cookie:session.cookie} : {}),
      ...(session.id ? {"x-stealth-session":session.id} : {}), ...extra
    });
  f.view = async session => {
    const r = await f.web("overview",undefined,session);
    assert.equal(r.status,200);
    return r.json();
  };
  return f;
}

async function challenge(f, email=address, web=true) {
  f.sqlite.exec("UPDATE email_challenges SET resend=0");
  const result = web ? await f.web("code",{email}) : await f.api("/v2/auth/code","POST",{email});
  assert.equal(result.status,202);
  const data = await result.json();
  assert.deepEqual(Object.keys(data).sort(),["challengeId","expiresSeconds","resendSeconds"]);
  assert.equal(data.resendSeconds,60);
  assert.equal(f.inbox.at(-1).to,email);
  return {email,challengeId:data.challengeId,code:f.inbox.at(-1).code};
}

async function login(f,email=address) {
  const result = await f.web("verify",{...await challenge(f,email),deviceName:"ignored",appVersion:"untrusted"});
  assert.equal(result.status,200);
  assert.deepEqual(await result.json(),{ok:true});
  const value=result.headers.get("set-cookie");
  assert.match(value,/^__Host-stealth-account=web\.[a-f0-9-]{36}\.[a-f0-9]{64}; Path=\/; Secure; HttpOnly; SameSite=Strict; Max-Age=43200$/);
  const cookie=value.split(";")[0];
  return {cookie,id:cookie.split(".")[1]};
}

async function desktop(f,email=address) {
  const data=await challenge(f,email,false);
  const result=await f.api("/v2/auth/verify","POST",{...data,deviceName:"Windows",appVersion:"RC4.0.0"});
  assert.equal(result.status,200);
  assert.equal(result.headers.get("set-cookie"),null);
  return result.json();
}

test("browser navigation and desktop probes share the health URL without caching each other's representation",async t=>{
  const f=setup(t);
  const get = (path,h={},method="GET")=>f.api(path,method,undefined,undefined,h);
  for(const h of [{},{accept:"*/*"},{accept:"application/json"},{accept:"application/json, text/html"},
    {accept:"text/html","sec-fetch-dest":"empty"},{accept:"text/html;q=0, */*"}]) {
    const response=await get("/health",h);
    assert.equal(response.status,200);
    assert.match(response.headers.get("vary"),/Accept, Sec-Fetch-Dest/i);
    assert.equal((await response.json()).accountProtocol,2);
  }
  const brand=await get("/account/brand.svg");
  assert.equal(brand.headers.get("content-type"),"image/svg+xml; charset=utf-8");
  assert.match(await brand.text(),/^<svg xmlns=/);
  const redirect=await get("/health",{accept:"text/html,application/xhtml+xml,*/*;q=0.8","sec-fetch-dest":"document"});
  assert.equal(redirect.status,302);
  assert.equal(redirect.headers.get("location"),"/");
  for(const [path,mime] of [["/","html"],["/account","html"],["/account/","html"],["/account/app.js","javascript"],["/account/app.css","css"]]) {
    const result=await get(path);
    assert.equal(result.status,200);
    assert.equal(result.headers.get("content-type"),"text/"+mime+"; charset=utf-8");
    assert.match(result.headers.get("cache-control"),/no-store/);
    assert.equal(result.headers.get("x-frame-options"),"DENY");
    assert.equal(result.headers.get("referrer-policy"),"no-referrer");
    const csp=result.headers.get("content-security-policy");
    assert.match(csp,/frame-ancestors 'none'/);
    assert.doesNotMatch(csp,/unsafe-|https:/);
    const source=await result.text();
    if(mime==="html") {
      assert.match(source,/autocomplete="one-time-code"/);
      assert.match(source,/name="viewport"/);
      assert.doesNotMatch(source,/type="password"|<script>|https:\/\//);
    }
    if(mime==="javascript") {
      assert.doesNotThrow(()=>new Function(source));
      assert.doesNotMatch(source,/innerHTML|document\.cookie|localStorage|sessionStorage|accessToken|\/v[12]\//);
    }
    assert.equal(await (await get(path,{},"HEAD")).text(),"");
  }
});

test("account page and favicon use the desktop Stealth aperture in light and dark themes",async t=>{
  const f=setup(t);
  const source=readFileSync(new URL("../Assets/AppIcon.svg",import.meta.url),"utf8");
  const geometry=Array.from(source.matchAll(/<path d="([^"]+)"/g), match=>match[1]).join(" ");
  assert.ok(geometry.length>50);
  const page=await (await f.api("/","GET")).text();
  const icon=await (await f.api("/account/brand.svg","GET")).text();
  assert.ok(icon.includes(geometry));
  assert.ok(page.includes(icon));
  assert.equal(page.split(geometry).length-1,2);
  for(const color of ["#152622","#91e5cd"]) assert.ok(icon.toLowerCase().includes(color));
  const css=await (await f.api("/account/app.css","GET")).text();
  assert.match(css,/prefers-color-scheme:dark/);
  assert.match(css,/prefers-reduced-motion:reduce/);
});

test("only same-origin JSON requests reach the browser API, and guest responses have no account metadata",async t=>{
  const f=setup(t);
  assert.deepEqual(await f.view(), {signedIn:false,service:{email:true,test:true,storage:"D1"}});
  delete f.env.RESEND_API_KEY;
  assert.equal((await f.view()).service.email,false);
  assert.equal((await f.web("code",{email:address})).status,503);
  f.enableEmail();
  f.env.TURNSTILE_SITE_KEY="synthetic_widget";
  f.env.TURNSTILE_SECRET_KEY=crypto.randomUUID();
  assert.deepEqual((await f.view()).service,{email:true,test:false,humanVerification:true,storage:"D1"});
  for (const extra of [{origin:""},{origin:"null"},{origin:"https://other.invalid"},{"sec-fetch-site":"cross-site"},
      {"x-stealth-web":""},{authorization:"Bearer invalid"}]) {
    assert.equal((await f.web("code",{email:address},{},extra)).status,403);
  }
  assert.equal((await f.api("/account/api/overview","GET")).status,403);
  assert.equal((await f.web("code",{email:address},{},{"content-type":"text/plain"})).status,415);
  assert.equal((await f.web("logout")).status,404);
  assert.equal((await f.web("unknown",{})).status,404);
  assert.equal((await f.web("code",{email:"a".repeat(5000)})).status,413);
  assert.equal(f.inbox.length,0);
});

test("email verification is single-use and channel-specific, and web sessions cannot read the vault",async t=>{
  const f=setup(t);
  const emailCode=await challenge(f);
  assert.equal((await f.web("code",{email:address})).status,429);
  assert.equal((await f.api("/v2/auth/verify","POST",emailCode)).status,400);
  assert.equal((await f.web("verify",emailCode)).status,200);
  assert.equal((await f.web("verify",emailCode)).status,400);
  assert.equal((await f.web("verify",await challenge(f,address,false))).status,400);
  const s=await login(f);
  const details=await f.view(s);
  assert.equal(details.signedIn,true);
  assert.ok(details.expiresIn > 43100 && details.expiresIn <= 43200);
  assert.equal(details.email,"mo•••@example.invalid");
  assert.deepEqual(details.sync,{linked:false,revision:0,bytes:0,updated:null});
  assert.equal(details.devices[0].name,"iPhone · Safari");
  assert.equal(details.devices[0].version,"Web");
  assert.equal(details.devices[0].current,true);
  assert.equal(details.devices[0].id,s.id);
  assert.equal(Date.parse(details.devices[0].expires)-Date.parse(details.devices[0].created),43200000);
  assert.doesNotMatch(JSON.stringify(details),/mobile@|authHash|kdfSalt|deviceId|userId|accessToken|token_hash/);
  const token=s.cookie.split("=")[1];
  assert.equal(f.sqlite.prepare("SELECT vault_access FROM account_sessions WHERE id=?").get(s.id).vault_access,0);
  for(const path of ["/v1/auth/me","/v1/sync/manifest","/v2/sync/manifest","/v2/devices"]) {
    assert.equal((await f.api(path,"GET",undefined,token)).status,401);
    assert.equal((await f.api(path,"GET",undefined,undefined,{cookie:s.cookie})).status,401);
  }
  assert.equal((await f.api("/v2/vaults/access","POST",{...proof,bind:true},token)).status,401);
  assert.equal((await f.web("code",{email:address},s)).status,409);
  const expired=await f.web("overview",undefined,{cookie:s.cookie+"0"});
  assert.equal(expired.status,401);
  assert.match(expired.headers.get("set-cookie"),/Max-Age=0/);
  f.sqlite.prepare("UPDATE sessions SET expires_at=1 WHERE id=?").run(s.id);
  assert.equal((await f.web("overview",undefined,s)).status,401);
});

test("browser changes are scoped to one account and one active tab session, with revocation in both directions",async t=>{
  const f=setup(t);
  const a=await login(f);
  const b=await login(f);
  const other=await login(f,"other@example.invalid");
  const pc=await desktop(f);
  assert.equal((await f.view(a)).devices.length,3);
  for(const path of ["rename","revoke-others","revoke","logout"]) {
    assert.equal((await f.web(path,{name:"Ignored",id:b.id},{...a,id:other.id})).status,409);
    assert.equal((await f.web(path,{name:"Ignored",id:b.id},{cookie:a.cookie})).status,409);
  }
  assert.equal((await f.web("revoke",{id:other.id},a)).status,404);
  assert.equal((await f.web("revoke",{id:a.id},a)).status,400);
  for(const name of ["\t", "x\nx", "a".repeat(65),"\u202Etest", 123]) {
    assert.equal((await f.web("rename",{name},a)).status,400);
  }
  const title="<b>个人手机</b>";
  assert.equal((await f.web("rename",{name:title},a)).status,200);
  const after=await f.view(a);
  assert.equal(after.devices[0].name,title);
  assert.equal(after.events[0].kind,"rename");
  const fromPC=await (await f.api("/v2/devices","GET",undefined,pc.accessToken)).json();
  assert.ok(fromPC.devices.some(d=>d.sessionId===a.id && d.deviceName===title));
  assert.equal((await f.api("/v2/devices/"+b.id,"DELETE",undefined,pc.accessToken)).status,200);
  assert.equal((await f.web("overview",undefined,b)).status,401);
  assert.equal((await f.web("revoke",{id:b.id},a)).status,404);
  assert.equal((await f.web("revoke",{id:pc.sessionId},a)).status,200);
  assert.equal((await f.api("/v2/devices","GET",undefined,pc.accessToken)).status,401);
  const c=await login(f);
  const d=await desktop(f);
  assert.equal((await (await f.web("revoke-others",{},a)).json()).count,2);
  assert.equal((await f.web("rename",{name:"blocked"},c)).status,401);
  assert.equal((await f.api("/v2/devices","GET",undefined,d.accessToken)).status,401);
  const final=await f.view(a);
  assert.equal(final.devices.length,1);
  assert.equal(final.events[0].kind,"revoke_others");
  assert.equal((await f.view(other)).devices.length,1);
  const out=await f.web("logout",{},a);
  assert.equal(out.status,200);
  assert.match(out.headers.get("set-cookie"),/Max-Age=0/);
  assert.equal((await f.web("overview",undefined,a)).status,401);
});

test("desktop bulk logout counts only active devices, keeps itself, and invalidates browser sessions",async t=>{
  const f=setup(t);
  const pc=await desktop(f), active=await login(f), expired=await login(f);
  f.sqlite.prepare("UPDATE sessions SET expires_at=1 WHERE id=?").run(expired.id);
  const remove=async()=> (await f.api("/v2/devices/revoke-others","POST",{},pc.accessToken)).json();
  assert.deepEqual(await remove(),{ok:true,revokedCount:1});
  assert.equal((await f.web("overview",undefined,active)).status,401);
  assert.deepEqual(await remove(),{ok:true,revokedCount:0});
});

test("a legacy account must complete migration in the desktop client",async t=>{
  const f=setup(t);
  const old=await (await f.seedLegacy({email:address,...proof})).json();
  const reply=await f.web("verify",await challenge(f));
  assert.equal(reply.status,403);
  assert.equal((await reply.json()).code,"legacy");
  assert.equal(reply.headers.get("set-cookie"),null);
  assert.equal((await f.api("/v1/auth/me","GET",undefined,old.accessToken)).status,200);
  const pc=await desktop(f);
  assert.equal((await f.api("/v2/vaults/access","POST",proof,pc.accessToken)).status,200);
  assert.equal((await f.view(await login(f))).sync.linked,true);
});

for (const kind of ["d1","r2"]) test(kind+" only counts the live snapshot, not previous, duplicate or pending ciphertext",async t=>{
  const f=setup(t);
  if(kind==="r2") f.enableR2();
  const pc=await desktop(f), s=await login(f);
  assert.equal((await f.view(s)).sync.linked,false);
  assert.equal((await f.api("/v2/vaults/access","POST",{...proof,bind:true},pc.accessToken)).status,200);
  const empty={linked:true,revision:0,updated:null,bytes:0};
  assert.deepEqual((await f.view(s)).sync,empty);
  const send=async (path,data,method="PUT",extra={})=>{
    const r=await f.api("/v2/sync/"+path,method,data,pc.accessToken,extra);
    assert.equal(r.status,200);
    return r;
  };
  const stage=async(base,bytes)=>{
    const head={"x-stealth-base-revision":String(base)};
    const part=new Uint8Array(bytes).fill(18);
    const stage=(await send("catalog",part,"PUT",head)).headers.get("x-stealth-stage");
    await send("manifest",part,"PUT",{...head,"x-stealth-stage":stage});
    return {stage,baseRevision:base,revision:base+1,partCount:0};
  };
  const first=await stage(0,14);
  const bytes=Uint8Array.of(5,6,7,8,9);
  const sha=Buffer.from(await crypto.subtle.digest("SHA-256",bytes)).toString("hex");
  await send("parts/"+sha,bytes);
  await send("index",{stage:first.stage,parts:[sha]},"POST");
  await send("index",{stage:first.stage,parts:[sha]},"POST");
  assert.deepEqual((await f.view(s)).sync,empty);
  await send("commit",{...first,partCount:1},"POST");
  const committed=(await f.view(s)).sync;
  assert.equal(committed.revision,1);
  assert.equal(committed.bytes,33);
  assert.ok(Date.parse(committed.updated)>0);
  const next=await stage(1,18);
  await stage(1,44);
  assert.deepEqual((await f.view(s)).sync,committed);
  await send("commit",next,"POST");
  const final=await f.view(s);
  assert.equal(final.sync.bytes,36);
  assert.equal(final.sync.revision,2);
  assert.equal(final.service.storage,kind.toUpperCase());
  assert.ok(!JSON.stringify(final).includes(sha));
});
