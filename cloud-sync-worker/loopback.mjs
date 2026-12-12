// Explicit local integration harness. In-memory SQLite, in-memory R2, and a
// capture-only mailbox. No production bindings, outbound email, or user data.
import { createServer } from "node:http";
import { fixture } from "./fixture.mjs";
import worker from "./worker.js";
import { resolve,join } from "node:path";
import { mkdirSync,writeFileSync,existsSync } from "node:fs";
const dir=resolve(process.argv[2]);
mkdirSync(dir);
const f=fixture();
if(!process.argv.includes("--d1")) f.enableR2();
// Only the isolated test process substitutes the provider. The real HTML, CSP,
// message bridge, client callback and worker-side validation are still exercised.
const verification=process.argv.includes("--verification");
const browser=process.argv.includes("--web");
let expireOnce=process.argv.includes("--expire-first-check");
const issued=new Map();
if (verification) {
  f.enableEmail();
  f.env.TURNSTILE_SITE_KEY="synthetic_widget";
  f.env.TURNSTILE_SECRET_KEY=crypto.randomUUID();
  globalThis.fetch=async(url, options)=>{
    if (url!=="https://challenges.cloudflare.com/turnstile/v0/siteverify" ||
        options.method!=="POST" || options.body.get("secret")!==f.env.TURNSTILE_SECRET_KEY)
      throw new Error("Unexpected provider request");
    const token=options.body.get("response"), action=issued.get(token);
    issued.delete(token);
    if(action && expireOnce) {
      expireOnce=false;
      return Response.json({success:false,"error-codes":["timeout-or-duplicate"]});
    }
    return Response.json({success:!!action, hostname:"127.0.0.1", action});
  };
} else globalThis.fetch=f.testSender();
const server=createServer(async(req,res)=>{
  try {
    if(req.headers.host!=="127.0.0.1:"+server.address().port ||
       (req.headers.origin && (!browser || req.headers.origin!=="http://"+req.headers.host)) ||
       (!browser && req.url.startsWith("/account/api/"))) {
      res.writeHead(403).end(); return;
    }
    if(verification && req.method==="GET" && /^\/fixture-(desktop|web)\.js$/.test(req.url)) {
      const desktop=req.url==="/fixture-desktop.js";
      // Allow the isolated native test to hold a temporary file before the
      // challenge returns, independent of machine speed or UI automation latency.
      if(desktop && existsSync(join(dir,"pause-check"))) {
        const deadline=Date.now()+12000;
        while(!existsSync(join(dir,"resume-check")) && Date.now()<deadline)
          await new Promise(resolve=>setTimeout(resolve,50));
        if(!existsSync(join(dir,"resume-check"))) { res.writeHead(503).end();return; }
      }
      const action=desktop ? "stealth_desktop" : "stealth_web", id=crypto.randomUUID();
      issued.set(id,action);
      res.writeHead(200,{"content-type":"text/javascript","cache-control":"no-store"});
      res.end('window.turnstile={render(node,options){node.textContent="本机模拟安全验证";'+
        'setTimeout(()=>options.action==="'+action+'" ? options.callback("'+id+'") : options["error-callback"](),650)}};');
      return;
    }
    const chunks=[];
    for await (const chunk of req) chunks.push(chunk);
    const body=chunks.length ? Buffer.concat(chunks) : undefined;
    const request=new Request("http://"+req.headers.host+req.url,{method:req.method,headers:req.headers,body});
    const sending=req.url==="/v2/auth/code" || req.url==="/account/api/code";
    if (sending) {
      const {email}=JSON.parse(body.toString());
      if(!email.endsWith("@example.invalid")) {res.writeHead(400).end();return;}
      // Separate synthetic computers can verify successively without a real minute's wait.
      f.sqlite.exec("UPDATE email_challenges SET resend=0");
    }
    // Seed an existing V1 account only inside this disposable local database.
    // The V5 Worker never accepts new registrations through the old endpoint.
    let response;
    if (req.url==="/v1/auth/register" && req.method==="POST") {
      const credentials=await request.json();
      if (!credentials.email?.endsWith("@example.invalid")) { res.writeHead(400).end(); return; }
      response=await f.seedLegacy(credentials);
    } else response=await worker.fetch(request,f.env);
    if(verification && response.ok && /^\/account\/check\/(desktop|web)$/.test(req.url)) {
      const source="/fixture-"+req.url.split("/").at(-1)+".js";
      const html=(await response.text()).replace("https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit",source);
      response=new Response(html,{headers:response.headers});
    }
    if(response.status===202 && sending) {
      const result=await response.clone().json();
      writeFileSync(join(dir,result.challengeId+".txt"),f.inbox.at(-1).code,{flag:"wx"});
    }
    res.writeHead(response.status,Object.fromEntries(response.headers));
    res.end(Buffer.from(await response.arrayBuffer()));
  } catch { res.writeHead(500).end(); }
});
server.listen(0,"127.0.0.1",()=>{
  writeFileSync(join(dir,"url.txt"),"http://127.0.0.1:"+server.address().port,{flag:"wx"});
});
const expires=Date.now()+30*60*1000;
const check=setInterval(()=>{
  if(Date.now()<expires && !existsSync(join(dir,"stop"))) return;
  clearInterval(check);
  server.close(()=>f.sqlite.close());
},500);
