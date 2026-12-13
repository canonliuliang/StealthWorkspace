// Served only as same-origin JavaScript. Keep directory data in this document
// for the authenticated session. Search terms never enter the URL.
export const adminClient=String.raw`"use strict";
(() => {
  const $=id=>document.getElementById(id);
  const node=(tag,value,cls)=>{
    const item=document.createElement(tag);
    if (value!==undefined) item.textContent=value;
    if (cls) item.className=cls;
    return item;
  };
  function button(label,fn,cls="link") {
    const item=node("button",label,cls);
    item.type="button";
    item.onclick=()=>fn(item);
    return item;
  }
  const decimal=1000000;
  const count=n=>n.toLocaleString("zh-CN");
  const size=bytes=>{
    if (bytes<1000) return bytes+" B";
    const unit=Math.min(5,Math.floor(Math.log10(bytes)/3));
    return Number((bytes/1000**unit).toFixed(2))+" "+["B","KB","MB","GB","TB","PB"][unit];
  };
  const quota=n=>n===null ? "跟随默认" : n%1000000000===0 && n ? count(n/1000000000)+" GB" : count(n/decimal)+" MB";
  const date=(n,short=false)=>new Date(n*1000).toLocaleString("zh-CN",{
    year:"numeric",month:"2-digit",day:"2-digit",...(!short && {hour:"2-digit",minute:"2-digit",hour12:false})
  });
  const dialog=$("dialog"),content=$("content"),actions=$("actions"),input=$("query");
  let session,data,busy=false,editUntil=0,expiry,notice,channel,pendingCheck=false,ended=false;
  let params={query:"",page:0,filter:"all"};
  try { channel=new BroadcastChannel("stealth-account"); } catch { /* Recheck on return. */ }
  function message(target,value="") {
    target.textContent=value;
    target.hidden=!value;
  }
  function toast(text) {
    clearTimeout(notice);
    message($("toast"),text);
    notice=setTimeout(()=>message($("toast")),3600);
  }
  function close() {
    if (dialog.open) dialog.close();
    content.replaceChildren();
    actions.replaceChildren();
    message($("dialogMessage"));
    $("title").textContent="";
  }
  function open(title) {
    content.replaceChildren();
    actions.replaceChildren();
    message($("dialogMessage"));
    $("title").textContent=title;
    if (!dialog.open) dialog.showModal();
    dialog.scrollTop=0;
    $("close").focus({preventScroll:true});
  }
  const paragraph=(value,cls)=>content.append(node("p",value,cls));
  const action=(value,fn,cls="primary")=>actions.append(button(value,fn,cls));
  $("close").onclick=()=>{if(!busy) close();};
  dialog.oncancel=e=>{e.preventDefault();if(!busy) close();};
  function clearPage() {
    ended=true; clearTimeout(expiry); close();
    $("dashboard").hidden=true;
    $("users").replaceChildren();
    input.value="";
    params={query:"",page:0,filter:"all"};
    for(const id of ["defaultBytes","total","verified","used","allCount","customCount","fullCount","range","owner","toast"]) message($(id));
    data=session=null;
  }
  function leave(to="/") {
    clearPage();
    location.replace(to);
  }
  async function request(path,payload) {
    const headers={"x-stealth-web":"1"};
    if (payload) headers["content-type"]="application/json";
    if (session) headers["x-stealth-session"]=session;
    const controller=new AbortController();
    const timer=setTimeout(()=>controller.abort(),18000);
    let r,value;
    try {
      r=await fetch("/account/api/"+path,{
        method:payload?"POST":"GET",redirect:"error",credentials:"same-origin",cache:"no-store",headers,
        body:payload ? JSON.stringify(payload) : undefined,signal:controller.signal
      });
      value=await r.json();
    } catch { throw new Error("连接中断，请刷新页面核对最新数据。"); }
    finally { clearTimeout(timer); }
    if (ended) throw new Error();
    if (!r.ok) {
      if (["denied","changed","expired"].includes(value.code)) leave();
      throw Object.assign(new Error(value.error || "请求失败，请重试。"),{code:value.code});
    }
    return value;
  }
  async function run(task,trigger) {
    if (busy || ended) return;
    busy=true;
    trigger?.setAttribute("aria-busy","true");
    $("dashboard").setAttribute("aria-busy","true");
    const active=[...document.querySelectorAll("button:not(:disabled)")];
    for (const item of active) item.disabled=true;
    input.readOnly=true;
    try { await task(); }
    catch (error) {
      if (ended) return;
      if (error.code==="reauth") promptLogout(true);
      else if (error.code==="stale_policy") { close(); toast(error.message); pendingCheck=true; }
      else if (dialog.open) message($("dialogMessage"),error.message);
      else message($("state"),error.message);
    } finally {
      busy=false;
      input.readOnly=false;
      trigger?.removeAttribute("aria-busy");
      $("dashboard").removeAttribute("aria-busy");
      for (const item of active) item.disabled=false;
      $("history").disabled=!data;
      $("prev").disabled=!data || params.page===0;
      $("next").disabled=!data || (params.page+1)*data.pageSize>=data.matched;
      if (pendingCheck && !ended) { pendingCheck=false; refresh(); }
    }
  }
  function row(user) {
    const item=node("div",undefined,"entry");
    item.setAttribute("role","listitem");
    const name=node("div",undefined,"name"),identity=node("div");
    const ref=node("small","#"+user.ref);
    if (user.self) ref.append(node("span","我","badge"));
    identity.append(node("strong",user.email),ref);
    const initial=node("span",Array.from(user.email)[0].toUpperCase(),"tile");
    initial.setAttribute("aria-hidden","true");
    name.append(initial,identity);
    const full=user.usedBytes>=user.limitBytes;
    const amount=node("div",undefined,"amount"+(full?" full":""));
    const pct=node("div",undefined,"pct");
    const values=size(user.usedBytes)+" / "+quota(user.limitBytes);
    const ratio=user.limitBytes ? user.usedBytes/user.limitBytes : 1;
    const hint=user.limitBytes===0 ? "禁止新增" : full ? "已达上限" :
      user.usedBytes && ratio<.01 ? "<1%" : Math.floor(ratio*100)+"%";
    pct.append(node("span",values),node("span",hint));
    const meter=node("progress");
    meter.max=1;
    meter.value=Math.min(ratio,1);
    meter.setAttribute("aria-label","已用空间");
    meter.setAttribute("aria-valuetext",values);
    meter.title=count(user.usedBytes)+" / "+count(user.limitBytes)+" 字节";
    amount.append(pct,meter);
    const state=node("div",!user.verified?"旧版账号":user.bound?"已关联保险箱":"未关联保险箱","activity-state");
    state.append(node("small",user.sessions+" 个有效会话"));
    const custom=user.overrideBytes!==null;
    const source=node("span",custom?"单独设置":"跟随默认","source"+(custom?" custom":""));
    const edit=button("调整",()=>editLimit(user),"modify");
    edit.setAttribute("aria-label","调整 "+user.email+" #"+user.ref+" 的额度");
    item.append(name,amount,state,source,edit);
    return item;
  }
  function render() {
    const {stats,users,matched,pageSize,page}=data;
    $("defaultBytes").textContent=quota(stats.defaultBytes);
    $("total").textContent=count(stats.users);
    $("used").textContent=size(stats.usedBytes);
    $("used").title=count(stats.usedBytes)+" 字节";
    $("verified").textContent=count(stats.verified)+" 已验证 · "+count(stats.linked)+" 已关联";
    $("allCount").textContent=count(stats.users);
    $("customCount").textContent=count(stats.custom);
    $("fullCount").textContent=count(stats.full);
    for (const f of document.querySelectorAll("[data-filter]")) f.setAttribute("aria-pressed",String(f.dataset.filter===params.filter));
    $("users").replaceChildren(...users.map(row));
    $("empty").hidden=users.length!==0;
    $("nav").hidden=matched<=pageSize;
    $("range").textContent=(matched>pageSize ? (page*pageSize+1)+" – "+(page*pageSize+users.length)+" · " : "")+"共 "+count(matched)+" 个账号";
    $("dashboard").hidden=false;
    message($("state"));
  }
  async function load(next) {
    const result=await request("admin/list",next);
    if (!result.users.length && next.page>0) return load({...next,page:0});
    data=result;
    params=next;
    editUntil=Date.now()+data.editSeconds*1000;
    render();
  }
  function refresh() {
    if (busy) { pendingCheck=true; return; }
    run(async()=>{
      const overview=await request("overview");
      const active=overview.devices?.find(d=>d.current)?.id;
      if (!overview.admin || !active || (session && session!==active)) { leave(); return; }
      session=active;
      clearTimeout(expiry);
      expiry=setTimeout(()=>leave("/?admin"),Math.max(0,overview.expiresIn)*1000);
      $("owner").textContent=overview.email+" · 管理员";
      await load(params);
    },$("refresh"));
  }
  $("refresh").onclick=refresh;
  $("search").onsubmit=e=>{e.preventDefault();run(()=>load({...params,page:0,query:input.value.trim()}));};
  input.oninput=()=>{ $("clear").hidden=!input.value && !params.query; };
  input.onkeydown=e=>{if(e.key==="Escape" && !busy) $("clear").click();};
  function reset(filter) {
    run(async()=>{
      await load({query:"",page:0,filter});
      input.value=""; input.oninput();
    });
  }
  $("reset").onclick=()=>reset("all");
  $("clear").onclick=()=>reset(params.filter);
  for (const f of document.querySelectorAll("[data-filter]")) f.onclick=()=>run(()=>load({...params,filter:f.dataset.filter,page:0,query:input.value.trim()}));
  $("prev").onclick=()=>run(()=>load({...params,page:params.page-1}));
  $("next").onclick=()=>run(()=>load({...params,page:params.page+1}));
  function promptLogout(reauth) {
    open(reauth?"重新验证邮箱":"退出当前账号？");
    paragraph(reauth?"修改额度需要最近 15 分钟内的登录。继续会退出当前浏览器，重新登录后回到管理后台。":"只退出当前浏览器，其他设备保持登录。");
    action(reauth?"重新登录":"退出登录",b=>run(async()=>{
      await request("logout",{});
      channel?.postMessage("changed");
      leave(reauth?"/?admin":"/");
    },b));
    action("取消",close,"secondary");
  }
  $("logout").onclick=()=>promptLogout(false);
  $("explain").onclick=()=>{
    open("云空间用量");
    paragraph("按已保存的加密数据计算，包括保留的历史版本和未完成的上传。不同版本共用的分片只计一次。");
    paragraph("1 MB 为 1,000,000 字节，1 GB 为 1,000 MB。每个账号独立使用自己的额度，调整额度不会预留存储。");
    paragraph("这里显示当前的同步用量。云服务商按整个账号的实际用量和请求数另行计费。");
    action("知道了",close);
  };
  $("history").onclick=()=>{
    open("调整记录");
    if (!data.history.length) paragraph("还没有调整过额度。");
    for (const entry of data.history) {
      const item=node("div",undefined,"audit");
      const title=node("div",entry.individual?entry.email||"已移除的账号":"默认额度");
      title.append(node("small",(entry.ref?"#"+entry.ref+" · ":"")+date(entry.at)+" · "+entry.actor));
      item.append(title,node("strong",quota(entry.oldBytes)+" → "+quota(entry.newBytes)));
      content.append(item);
    }
    if (data.history.length) paragraph("显示最近 8 次调整。","explanation");
  };
  function editLimit(user=null) {
    if (Date.now()>=editUntil) { promptLogout(true);return; }
    const {defaultBytes,users,custom,revision}=data.stats;
    const scope=user?"user":"default";
    const current=user ? user.overrideBytes : defaultBytes;
    const affected=users-custom;
    const target=user ? user.email+" · #"+user.ref : "默认额度";
    open(user?"调整个人额度":"调整默认额度");
    if (user) {
      paragraph(target,"target");
      paragraph("注册于 "+date(user.created,true)+" · 已用 "+size(user.usedBytes)+" / "+quota(user.limitBytes),"sub");
    } else paragraph("将应用于 "+count(affected)+" 个跟随默认额度的账号和之后的新用户。单独设置的额度不受影响。","sub");
    const label=node("label","云空间额度");
    label.htmlFor="amount";
    const field=node("div",undefined,"field unit"),amount=node("input");
    amount.id="amount";
    amount.inputMode="numeric";
    amount.autocomplete="off";
    amount.value=String((current ?? defaultBytes)/decimal);
    amount.setAttribute("aria-describedby","limitNote");
    field.append(amount,node("span","MB"));
    const presets=node("div",undefined,"presets");
    for (const num of [100,500,1000,5000]) {
      const preset=button(quota(num*decimal),()=>{ amount.value=String(num);update(); },"");
      preset.dataset.value=String(num);
      presets.append(preset);
    }
    content.append(label,field,presets);
    const note=node("p","输入整数 MB。设为 0 将停止新增，已有资料仍可下载。","explanation");
    note.id="limitNote";
    content.append(note);
    function update() {
      for (const p of presets.children) p.setAttribute("aria-pressed",String(amount.value===p.dataset.value));
      message($("dialogMessage"));
      amount.removeAttribute("aria-invalid");
    }
    amount.oninput=update;
    update();
    function review(next) {
      if (revision!==data.stats.revision) { close();toast("额度刚刚更新，请重新选择。");return; }
      if (next===current) { message($("dialogMessage"),"额度未改变。");return; }
      const effective=next ?? defaultBytes;
      open(next===null?"恢复默认额度？":"确认调整额度？");
      if (user) paragraph(target,"target");
      const values=node("dl");
      for (const [k,v] of [["当前额度",quota(current)+(current===null?" · "+quota(defaultBytes):"")],
        ["调整后",quota(next)+(next===null?" · "+quota(defaultBytes):"")]]) {
        const fact=node("div");
        fact.append(node("dt",k),node("dd",v)); values.append(fact);
      }
      content.append(values);
      if (!user) paragraph("将影响 "+count(affected)+" 个现有账号和之后的新用户。");
      else paragraph(next===null?"今后跟随默认额度。":"仅对这个账号生效，之后调整默认额度时保持此值。");
      if (!effective || user && user.usedBytes>=effective || !user && effective<defaultBytes)
        paragraph("已达上限的账号无法新增数据。现有资料会保留，仍可下载。","warn");
      action("确认保存",b=>run(async()=>{
        await request("admin/quota",{scope,ref:user?.ref,limitBytes:next,revision});
        close();
        channel?.postMessage("changed");
        toast("已保存"+(user?"个人额度":"默认额度"));
        await load(params);
      },b));
      action("返回修改",()=>editLimit(user),"secondary");
    }
    const save=button("下一步",()=>{
      const value=amount.value.trim();
      const bytes=Number(value)*decimal;
      if (!/^\d+$/.test(value) || !Number.isSafeInteger(bytes)) {
        amount.setAttribute("aria-invalid","true");
        message($("dialogMessage"),"请输入 0 至 9,007,199,254 之间的整数 MB。");
        amount.focus();
        return;
      }
      review(bytes);
    },"primary");
    actions.append(save);
    if (user && current!==null) action("恢复默认 · "+quota(defaultBytes),()=>review(null),"secondary");
    amount.onkeydown=e=>{ if(e.key==="Enter" && !e.isComposing) { e.preventDefault();save.click(); } };
    amount.focus();amount.select();
  }
  $("editDefault").onclick=()=>editLimit();
  window.addEventListener("pagehide",clearPage);
  window.addEventListener("pageshow",e=>{ if (e.persisted) location.reload(); });
  document.addEventListener("visibilitychange",()=>{ if (document.visibilityState==="visible") refresh(); });
  if (channel) channel.onmessage=refresh;
  refresh();
})();
`;
