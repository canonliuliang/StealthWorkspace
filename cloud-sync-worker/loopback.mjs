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
f.enableEmail();
if(!process.argv.includes("--d1")) f.enableR2();
const server=createServer(async(req,res)=>{
  try {
    if(req.headers.host!=="127.0.0.1:"+server.address().port || req.headers.origin) {
      res.writeHead(403).end(); return;
    }
    const chunks=[];
    for await (const chunk of req) chunks.push(chunk);
    const body=chunks.length ? Buffer.concat(chunks) : undefined;
    const request=new Request("http://"+req.headers.host+req.url,{method:req.method,headers:req.headers,body});
    if (req.url==="/v2/auth/code") {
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
    if(response.status===202 && req.url==="/v2/auth/code") {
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
