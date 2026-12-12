import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { fixture } from "./fixture.mjs";
import { mailPolicy } from "./account-verification.js";

const email="test@example.invalid";
const site="synthetic_widget_key";
const origin="https://fixture.invalid";
const snapshotSql=readFileSync(new URL("./ops/account-status.sql",import.meta.url),"utf8");
const webHeaders={origin,"x-stealth-web":"1","sec-fetch-site":"same-origin","content-type":"application/json"};
function setup(t,protectedLogin=true) {
  const f=fixture();
  t.after(()=>f.sqlite.close());
  if(protectedLogin) {
    f.enableEmail();
    f.env.TURNSTILE_SECRET_KEY=crypto.randomUUID();
    f.env.TURNSTILE_SITE_KEY=site;
  } else t.mock.method(globalThis,"fetch",f.testSender());
  const post=(data,web=false)=>f.api(web?"/account/api/code":"/v2/auth/code","POST",data,null,web?webHeaders:{});
  const view=async()=> (await f.api("/account/api/overview","GET",undefined,null,webHeaders)).json();
  const health=async()=> (await f.api("/health","GET")).json();
  const send=async(target=email)=> {
    const res=await post({email:target});
    assert.equal(res.status,202);
    return {email:target,code:f.inbox.at(-1).code,challengeId:(await res.json()).challengeId};
  };
  return {...f,post,view,health,send};
}
test("owner snapshot reports only aggregate counts, never changes records or returns a user identifier",async t=>{
  const f=setup(t,false);
  const snapshot=()=>({...f.sqlite.prepare(snapshotSql).get()});
  const base=snapshot();
  assert.deepEqual(base,{utc_day:base.utc_day,registered_accounts:0,verified_accounts:0,bound_vaults:0,
    unexpired_sessions:0,locked_vault_checks:0,usable_codes:0,send_attempts_today:null});
  const first=await f.send();
  assert.deepEqual(snapshot(),{...base,usable_codes:1,send_attempts_today:1});
  assert.equal((await f.api("/v2/auth/verify","POST",first)).status,200);
  const changes=()=>f.sqlite.prepare("SELECT total_changes() AS n").get().n;
  const before=changes();
  assert.deepEqual(snapshot(),{...base,registered_accounts:1,verified_accounts:1,unexpired_sessions:1,send_attempts_today:1});
  assert.equal(changes(),before);
  f.sqlite.exec("UPDATE send_limits SET window=0");
  assert.equal(snapshot().send_attempts_today,0);
  assert.notEqual((await f.api("/ops/account-status.sql","GET")).status,200);
});
test("public Resend sending requires both keys, and a partial configuration never silently turns verification off", async t=>{
  const f=setup(t,false);
  delete f.env.EMAIL;
  f.env.RESEND_API_KEY=crypto.randomUUID();
  f.env.MAIL_FROM="Stealth <onboarding@resend.dev>";
  assert.deepEqual(mailPolicy(f.env),{required:false,test:true,ready:true,daily:90});
  assert.equal((await f.health()).emailTest,true);
  f.env.MAIL_FROM="Stealth <noreply@auth.stealthworkspace.win>";
  assert.deepEqual(mailPolicy(f.env),{required:true,test:false,ready:false,daily:90});
  assert.equal((await f.health()).emailLogin,false);
  assert.equal((await f.post({email})).status,503);
  for(const [keyName,value] of [["TURNSTILE_SITE_KEY",site],["TURNSTILE_SECRET_KEY",crypto.randomUUID()]]) {
    f.env[keyName]=value;
    assert.equal((await f.view()).service.email,false);
    assert.equal((await f.post({email},true)).status,503);
    delete f.env[keyName];
  }
  f.env.TURNSTILE_SITE_KEY=site;
  f.env.TURNSTILE_SECRET_KEY=crypto.randomUUID();
  assert.deepEqual((await f.view()).service,{email:true,humanVerification:true,test:false,storage:"D1"});
  assert.equal((await f.health()).humanVerification,true);
  assert.equal((await f.post({email})).status,403);
  f.env.AUTH_EMAIL_DAILY_LIMIT="bad";
  assert.equal((await f.health()).emailLogin,false);
});
test("a native email binding cannot inherit an exemption from a restricted test sender",async t=>{
  const f=setup(t,false);
  const testAddress=f.env.MAIL_FROM;
  f.enableEmail();
  f.env.MAIL_FROM=testAddress;
  assert.deepEqual(mailPolicy(f.env),{required:true,test:false,ready:false,daily:1000});
  assert.equal((await f.post({email})).status,503);
  delete f.env.RESEND_API_KEY;
  f.env.MAIL_FROM="stealth@example.invalid";
  assert.equal((await f.post({email},true)).status,503);
  f.env.TURNSTILE_SITE_KEY=site;
  assert.equal((await f.health()).emailLogin,false);
  f.env.TURNSTILE_SECRET_KEY=crypto.randomUUID();
  assert.equal((await f.health()).emailLogin,true);
  assert.equal((await f.post({email})).status,403);
  f.env.AUTH_EMAIL_DAILY_LIMIT="0";
  assert.equal((await f.health()).emailLogin,false);
  assert.equal((await f.post({email},true)).status,503);
  assert.equal(f.inbox.length,0);
  assert.equal(f.sqlite.prepare(snapshotSql).get().send_attempts_today,null);
});
test("challenge assets are separate from the account page and never expose secrets",async t=>{
  const f=setup(t);
  for(const path of ["/","/account","/account/check/web","/account/check/desktop","/account/check.js","/account/check.css","/health"]){
    const response=await f.api(path,"GET");
    assert.equal(response.status,200);
    const source=await response.text();
    for(const key of ["TOKEN_SECRET","TURNSTILE_SECRET_KEY"])assert.ok(!source.includes(f.env[key]));
    if(path==="/account/check.js") assert.doesNotThrow(()=>new Function(source));
    if(path.startsWith("/account/check/")) {
      const frame=path.endsWith("/web");
      assert.equal(response.headers.get("x-frame-options"),frame?"SAMEORIGIN":"DENY");
      assert.match(response.headers.get("content-security-policy"),/frame-src https:\/\/challenges\.cloudflare\.com/);
      assert.ok(source.includes(site));
      assert.ok(source.includes(frame?"stealth_web":"stealth_desktop"));
      assert.doesNotMatch(source,/type="email"|type="password"|accessToken/);
      assert.equal(await (await f.api(path,"HEAD")).text(),"");
    } else if(path==="/"||path==="/account"){
      assert.ok(!source.includes(site));
      assert.doesNotMatch(source,/challenges\.cloudflare\.com/);
      assert.match(response.headers.get("content-security-policy"),/script-src 'self';/);
    }
  }
  f.env.TURNSTILE_SITE_KEY='"><script>fake</script>';
  assert.equal((await f.api("/account/check/web","GET")).status,404);
  assert.equal((await f.post({email})).status,503);
});
test("both clients check the issuing hostname and action before reserving a send; no email reaches the verifier",async t=>{
  const f=setup(t);
  const checks=[];
  const good={success:true,hostname:"fixture.invalid",action:"stealth_desktop"};
  let result=good;
  t.mock.method(globalThis,"fetch",async(url,init)=>{
    assert.equal(url,"https://challenges.cloudflare.com/turnstile/v0/siteverify");
    assert.equal(init.redirect,"error");
    assert.equal(init.method,"POST");
    assert.deepEqual([...init.body.keys()].sort(),["response","secret"]);
    assert.equal(init.body.get("secret"),f.env.TURNSTILE_SECRET_KEY);
    checks.push(init.body.get("response"));
    if(result instanceof Error)throw result;
    return result instanceof Response?result:Response.json(result);
  });
  for(const verification of [undefined,"",true,123,"x".repeat(2049),"bad value"]){
    assert.equal((await f.post({email,verification})).status,403);
  }
  assert.deepEqual(checks,[]);
  const send=web=>f.post({email,verification:"test-synthetic-check"},web);
  for(result of [{...good,hostname:"unrelated.invalid"},{...good,action:"stealth_web"},
      {success:false,"error-codes":["timeout-or-duplicate"]}]){
    assert.equal((await send(false)).status,403);
  }
  result=good;
  assert.equal((await send(true)).status,403);
  for(result of [new Error("offline"),new Response(null,{status:502}),new Response("not json"),
      {success:false,"error-codes":["internal-error"]},new Response("x".repeat(17000))]){
    const response=await send(false);
    assert.equal(response.status,503);
    assert.equal((await response.json()).code,"check_unavailable");
  }
  assert.equal(f.inbox.length,0);
  assert.equal(f.sqlite.prepare("SELECT count(*) AS n FROM email_challenges").get().n,0);
  assert.equal(f.sqlite.prepare("SELECT count(*) AS n FROM send_limits").get().n,0);
  result=good;
  assert.equal((await send(false)).status,202);
  result={...good,action:"stealth_web"};
  assert.equal((await f.post({email:"other@example.invalid",verification:"web-token"},true)).status,202);
  assert.equal(f.inbox.length,2);
  assert.ok(checks.every(v=>v==="test-synthetic-check"||v==="web-token"));
});
test("global daily budget is shared by web and desktop and cannot be overspent by parallel sends",async t=>{
  const f=setup(t,false);
  f.env.AUTH_EMAIL_DAILY_LIMIT="3";
  assert.equal((await f.post({email},true)).status,202);
  const result=await Promise.all(Array.from({length:7},(_,i)=>f.post({email:"case"+i+"@example.invalid"},i%2===0)));
  assert.equal(result.filter(r=>r.status===202).length,2);
  assert.equal(result.filter(r=>r.status===429).length,5);
  assert.equal(f.inbox.length,3);
  assert.equal(f.sqlite.prepare("SELECT used FROM send_limits WHERE scope='account-mail-day'").get().used,3);
  f.sqlite.exec("UPDATE send_limits SET window=0 WHERE scope='account-mail-day'");
  assert.equal((await f.post({email:"tomorrow@example.invalid"})).status,202);
  assert.equal(f.inbox.length,4);
});
test("a custom sender needs a fresh successful check, each provider gets only its own payload",async t=>{
  const f=setup(t);
  delete f.env.EMAIL;
  f.env.RESEND_API_KEY=crypto.randomUUID();
  f.env.MAIL_FROM="Stealth <noreply@auth.example.invalid>";
  const verification=crypto.randomUUID(), seen=new Set(), calls=[];
  let message,id;
  t.mock.method(globalThis,"fetch",async(url,init)=>{
    calls.push(url);
    assert.equal(init.method,"POST");
    assert.equal(init.redirect,"error");
    if(url==="https://challenges.cloudflare.com/turnstile/v0/siteverify") {
      assert.equal(init.body.get("secret"),f.env.TURNSTILE_SECRET_KEY);
      assert.ok(!init.body.toString().includes(f.env.RESEND_API_KEY));
      const value=init.body.get("response");
      const success=value===verification && !seen.has(value);
      seen.add(value);
      return Response.json({success,hostname:"fixture.invalid",action:"stealth_desktop"});
    }
    assert.equal(url,"https://api.resend.com/emails");
    assert.equal(init.headers.authorization,"Bearer "+f.env.RESEND_API_KEY);
    id=init.headers["idempotency-key"];
    message=JSON.parse(init.body);
    for (const value of [verification,f.env.TOKEN_SECRET,f.env.TURNSTILE_SECRET_KEY,f.env.RESEND_API_KEY])
      assert.equal(init.body.includes(value),false);
    return Response.json({id:crypto.randomUUID()});
  });
  assert.equal((await f.post({email})).status,403);
  assert.equal(calls.length,0);
  const res=await f.post({email,verification});
  assert.equal(res.status,202);
  const body=await res.json();
  assert.equal(id,body.challengeId);
  assert.equal(message.from,f.env.MAIL_FROM);
  assert.equal(message.to,email);
  const code=message.text.match(/\b\d{6}\b/)[0];
  assert.ok(message.html.includes(code));
  assert.equal((await f.post({email:"other@example.invalid",verification})).status,403);
  assert.equal(calls.length,3);
  assert.equal((await f.api("/v2/auth/verify","POST",{challengeId:id,email,code})).status,200);
  assert.equal(f.sqlite.prepare(snapshotSql).get().send_attempts_today,1);
});
test("lost provider response and daily cap leave the delivered code and remaining guesses intact",async t=>{
  for (const failure of ["limit","delivery"]) {
    const f=setup(t,false);
    f.env.AUTH_EMAIL_DAILY_LIMIT=failure==="limit"?"1":"5";
    const first=await f.send();
    f.sqlite.exec("UPDATE email_challenges SET resend=0,attempts=4");
    if(failure==="delivery") t.mock.method(globalThis,"fetch",async()=>{throw new Error("provider down")});
    const rejected=await f.post({email},true);
    assert.equal(rejected.status,failure==="limit"?429:503);
    const row=f.sqlite.prepare("SELECT attempts,id,delivered FROM email_challenges").get();
    assert.equal(row.attempts,4);
    assert.equal(row.id,first.challengeId);
    assert.equal(row.delivered,1);
    assert.equal((await f.api("/v2/auth/verify","POST",first)).status,200);
    assert.equal((await f.api("/v2/auth/verify","POST",first)).status,400);
    assert.equal(f.inbox.length,1);
  }
});
