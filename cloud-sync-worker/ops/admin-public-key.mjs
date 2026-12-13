// Local enrollment only. No command line credentials, network or file output.
// The only exportable result is a salted Ed25519 PUBLIC key.
import { createPrivateKey, createPublicKey, pbkdf2Sync, randomBytes } from "node:crypto";
import { pathToFileURL } from "node:url";
import { emitKeypressEvents } from "node:readline";

export function publicRecord(first,second,salt=randomBytes(16)) {
  if (typeof first!=="string" || first.length<12 || first.length>160 || first.includes("\0") ||
      typeof second!=="string" || !/^[0-9]{6}$/.test(second) || salt.length!==16)
    throw new Error("第一道密码需要 12 至 160 个字符，第二道需要 6 位数字。");
  const input=Buffer.from("Stealth Admin v1\0"+first+"\0"+second);
  const seed=pbkdf2Sync(input,salt,600000,32,"sha256");
  const der=Buffer.concat([Buffer.from("302e020100300506032b657004220420","hex"),seed]);
  try {
    const key=createPrivateKey({format:"der",type:"pkcs8",key:der});
    const publicKey=createPublicKey(key).export({format:"jwk"}).x;
    return {salt:salt.toString("hex"),verify_key:Buffer.from(publicKey,"base64url").toString("hex")};
  } finally { input.fill(0);seed.fill(0);der.fill(0); }
}

async function main() {
  const stream=process.stdin;
  if (!stream.isTTY || !stream.setRawMode || process.argv.length!==2)
    throw new Error("请直接在交互终端运行，不要在命令行填写密码。");
  emitKeypressEvents(stream);
  stream.setRawMode(true);
  if (!stream.isRaw) throw new Error("终端不能关闭回显。");
  stream.resume();
  const read=prompt=>new Promise((resolve,reject)=>{
    let value="";
    function keypress(str,key) {
      if (key?.name==="return" || key?.name==="enter" || key?.ctrl && key.name==="c") {
        stream.off("keypress",keypress);
        process.stderr.write("\r\n");
        if (key?.ctrl) reject(new Error("已取消。"));
        else resolve(value);
      } else if (key?.name==="backspace") value=Array.from(value).slice(0,-1).join("");
      else if (!key?.ctrl && !key?.meta && str && !/\p{C}/u.test(str)) value+=str;
    }
    stream.on("keypress",keypress);
    process.stderr.write(prompt);
  });
  let first,second;
  try {
    first=await read("第一道管理密码（不回显） > ");
    second=await read("第二道管理密码（不回显） > ");
    console.log(JSON.stringify(publicRecord(first,second)));
  } finally {
    first=second="";
    stream.setRawMode(false);
    stream.pause();
  }
}

if (process.argv[1] && import.meta.url===pathToFileURL(process.argv[1]).href) {
  main().catch(err=>{ console.error(err.message);process.exitCode=1; });
}
