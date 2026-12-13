// No credentials or account data are persisted by the page. The Worker sets a
// short-lived HttpOnly cookie. All names from the service are plain text.
export const client = String.raw`"use strict";
(() => {
  const el = id => document.getElementById(id);
  const text = (tag, value, cls) => {
    const node = document.createElement(tag);
    if (value !== undefined) node.textContent = value;
    if (cls) node.className = cls;
    return node;
  };
  function icon(name) {
    const ns = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(ns, "svg");
    const use = document.createElementNS(ns, "use");
    use.setAttribute("href", "#i-" + name);
    svg.setAttribute("aria-hidden","true");
    svg.classList.add("icon");
    svg.append(use);
    return svg;
  }
  const dialog = el("dialog"), content = el("content"), actions = el("actions");
  const email = el("email"), code = el("code");
  let account, service, challenge, busy = false, connected = false;
  let resendTimer, expiryTimer, toastTimer, lastRead = 0;
  const current = () => account?.devices.find(d => d.current);
  let channel;
  try { channel = new BroadcastChannel("stealth-account"); } catch { /* Recheck on visibility change. */ }
  const online = () => {
    el("status").dataset.state = connected ? "online" : "offline";
    el("statusText").textContent = connected ? "服务在线" : "连接中断";
    el("retry").hidden = connected;
    el("limit").hidden = !service?.email || !!challenge || !connected;
    el("note").textContent = service?.test ? "测试期间仅支持 Resend 注册邮箱" : "首次验证后会自动创建 Stealth 账号";
  };
  const showError = (value = "") => {
    const target = dialog.open ? el("dialogMessage") : el("message");
    target.textContent = value;
    target.hidden = !value;
  };
  function toast(message) {
    clearTimeout(toastTimer);
    el("toast").textContent = message;
    el("toast").hidden = false;
    toastTimer = setTimeout(() => { el("toast").hidden = true; }, 3500);
  }

  async function api(path, payload) {
    const headers = { "x-stealth-web":"1" };
    if (payload) headers["content-type"] = "application/json";
    if (current()) headers["x-stealth-session"] = current().id;
    const controller = new AbortController();
    // A code request can include an 8 second verification and a 10 second delivery.
    const timeout = setTimeout(() => controller.abort(), path === "code" ? 30000 : 18000);
    let response, data;
    try {
      response = await fetch("/account/api/" + path, {
        method:payload ? "POST" : "GET", headers,
        cache:"no-store", redirect:"error", credentials:"same-origin",
        body:payload ? JSON.stringify(payload) : undefined, signal:controller.signal
      });
      // Cloudflare can return a non-JSON 429 before a request reaches the Worker.
      data = response.status === 429 ? {code:"rate_limited",error:"请求过于频繁，请稍后重试。"} : await response.json();
    } catch {
      connected = false;
      online();
      throw new Error("连接失败，请检查网络后重试。");
    } finally { clearTimeout(timeout); }
    connected = response.status < 500 || data.code === "mail_unavailable" || data.code === "check_unavailable";
    online();
    if (!response.ok) {
      const message = data.code === "mail_unavailable" && service?.test ?
        "请使用 Resend 注册邮箱。若地址正确，请稍后重试。" : data.error;
      throw Object.assign(new Error(message || "操作失败，请稍后再试。"), { code:data.code });
    }
    return data;
  }

  function countdown() {
    const seconds = Math.max(0, Math.ceil(((challenge?.resend || 0) - Date.now()) / 1000));
    el("resend").disabled = busy || seconds > 0;
    el("resend").textContent = seconds ? seconds + " 秒后重新发送" : "重新发送验证码";
    if (!seconds) clearInterval(resendTimer);
  }
  function controls() {
    el("send").disabled = busy || !connected || !service?.email;
    el("status").disabled = el("privacy").disabled = busy && !account;
    el("verify").disabled = el("change").disabled = el("retry").disabled = busy;
    code.readOnly = email.readOnly = busy;
    el("refresh").disabled = busy;
    for (const button of actions.querySelectorAll("button")) button.disabled = busy;
    countdown();
  }
  async function run(button, operation) {
    if (busy) return;
    busy = true;
    controls();
    button?.setAttribute("aria-busy", "true");
    try {
      await operation();
    } catch (error) {
      if (["expired","changed","gone"].includes(error.code)) {
        if (error.code !== "gone") signOut();
        else dialog.close();
        try { await read(); } catch { /* Offer a manual retry below. */ }
        toast(error.message);
      } else if (error.name === "AbortError") {
        if (!account) (challenge ? code : email).focus();
      } else if (dialog.open || !account) {
        showError(error.message);
        if (error.code === "invalid_code") {
          code.value = "";
          code.setAttribute("aria-invalid","true");
          paintDigits();
        }
      } else toast(error.message);
    } finally {
      busy = false;
      controls();
      button?.removeAttribute("aria-busy");
      document.body.classList.remove("loading");
    }
  }

  function paintDigits() {
    const value = code.value.replace(/[^0-9]/g,"").slice(0,6);
    if (code.value !== value) code.value = value;
    const cursor = Math.min(5, code.selectionStart ?? value.length);
    el("digits").querySelectorAll("span").forEach((slot,i) => {
      slot.textContent = value[i] || "";
      slot.classList.toggle("active", i === cursor);
      slot.setAttribute("aria-hidden","true");
    });
  }
  function step(next) {
    challenge = next;
    clearInterval(resendTimer);
    el("emailForm").hidden = !!next;
    el("codeForm").hidden = !next;
    el("heading").textContent = next ? "输入验证码" : "登录 Stealth";
    el("intro").textContent = next ? "验证码已发送至 " + next.email + "，5 分钟内有效" :
      "查看云端同步状态，管理已登录的设备";
    code.value = "";
    code.removeAttribute("aria-invalid");
    email.removeAttribute("aria-invalid");
    showError();
    paintDigits();
    online();
    if (next) { countdown(); resendTimer = setInterval(countdown,1000); }
  }
  // The provider runs in a temporary frame. The form, email and code never enter
  // its URL or message payload. Only accept a reply from this particular frame.
  function verifyHuman() {
    return new Promise((resolve,reject) => {
      const panel = el("checkPanel"), host = el("checkFrame"), cancel = el("cancelCheck");
      const frame = document.createElement("iframe");
      frame.title = "安全验证";
      frame.referrerPolicy = "no-referrer";
      frame.src = "/account/check/web";
      const error = () => new Error("安全验证未完成，请检查网络后重试。");
      const end = (result,reason) => {
        clearTimeout(timeout);
        window.removeEventListener("message",receive);
        window.removeEventListener("pagehide",stop);
        cancel.onclick = null;
        frame.onerror = null;
        frame.remove();
        panel.hidden = true;
        if (reason) reject(reason);
        else resolve(result);
      };
      const stop = () => end(null,new DOMException("取消","AbortError"));
      const receive = event => {
        if (event.origin !== location.origin || event.source !== frame.contentWindow) return;
        const token = event.data?.stealthCheck;
        if (typeof token !== "string") return;
        if (!token || token.length > 2048) end(null,error());
        else end(token);
      };
      const timeout = setTimeout(() => end(null,error()),120000);
      window.addEventListener("message",receive);
      window.addEventListener("pagehide",stop);
      cancel.onclick = stop;
      frame.onerror = () => end(null,error());
      panel.hidden = false;
      frame.classList.toggle("compact",host.clientWidth < 322);
      host.replaceChildren(frame);
      panel.scrollIntoView({block:"nearest"});
    });
  }
  function send(button) {
    const value = email.value.trim();
    if (!email.validity.valid || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(value)) {
      email.setAttribute("aria-invalid","true");
      showError("请输入有效的邮箱地址。");
      email.focus();
      return;
    }
    showError();
    run(button, async () => {
      const verification = service?.humanVerification ? await verifyHuman() : undefined;
      const result = await api("code",{email:value,verification});
      step({email:value,challengeId:result.challengeId,resend:Date.now()+result.resendSeconds*1000});
      code.readOnly = false;
      code.focus();
    });
  }
  el("emailForm").onsubmit = e => { e.preventDefault(); if (!el("send").disabled) send(el("send")); };
  el("resend").onclick = () => send(el("resend"));
  el("change").onclick = () => { step(); email.focus(); };
  email.oninput = () => { email.removeAttribute("aria-invalid"); if (connected && service?.email) showError(); };
  code.oninput = () => { code.removeAttribute("aria-invalid"); paintDigits(); showError(); };
  for (const event of ["focus","keyup","click","select"]) code.addEventListener(event,paintDigits);
  el("codeForm").onsubmit = e => {
    e.preventDefault();
    if (!challenge || busy) return;
    if (!/^[0-9]{6}$/.test(code.value)) {
      showError("请输入邮件中的 6 位验证码。");
      code.setAttribute("aria-invalid","true");
      code.focus();
      return;
    }
    showError();
    run(el("verify"),async () => {
      await api("verify",{email:challenge.email,challengeId:challenge.challengeId,code:code.value});
      email.value = code.value = "";
      paintDigits();
      try { await read(); } finally { if (!account) step(); }
      if (!account) throw new Error("请允许此站点使用 Cookie 后重新登录。");
      channel?.postMessage("changed");
      el("identity").focus({preventScroll:true});
    });
  };

  const two = n => String(n).padStart(2, "0");
  function date(value, short = false) {
    if (!value) return "暂无记录";
    const d = new Date(value), now = new Date();
    const time = two(d.getHours()) + ":" + two(d.getMinutes());
    if (short && now.toDateString() === d.toDateString()) return "今天 " + time;
    const year = short && d.getFullYear() === now.getFullYear() ? "" : d.getFullYear() + "/";
    return year + two(d.getMonth()+1) + "/" + two(d.getDate()) + " " + time;
  }
  function size(bytes) {
    if (bytes < 1000) return bytes + " B";
    const unit = Math.min(5,Math.floor(Math.log10(bytes) / 3));
    return Number((bytes/1000**unit).toFixed(2)) + " " + ["B","KB","MB","GB","TB","PB"][unit];
  }
  const eventTypes = {
    login:["登录账号","logIn"], logout:["退出登录","logOut"], rename:["修改设备名称","edit"],
    revoke:["退出指定设备","shield"], revoke_others:["退出其他设备","shield"],
    bind:["关联保险箱","lock"], migrated:["升级账号","person"], rotate:["更新保险箱密钥","lock"]
  };
  const tile = (symbol,cls) => {
    const t = text("span","","tile " + cls);
    t.append(icon(symbol));
    return t;
  };
  function copy(title, detail) {
    const part = text("span",undefined,"copy");
    const strong = text("strong",title), small = text("small",detail);
    strong.dir = small.dir = "auto";
    part.append(strong,small);
    return part;
  }
  function activity(event) {
    const row = text("div",undefined,"event");
    const [label,symbol] = Object.hasOwn(eventTypes,event.kind) ? eventTypes[event.kind] : ["账号活动","time"];
    const time = text("time",date(event.at,true));
    time.dateTime = event.at;
    time.title = date(event.at);
    row.append(tile(symbol,event.kind==="login"?"accent":""),copy(label,event.device),time);
    return row;
  }
  function device(d) {
    const row = text("button",undefined,"device");
    row.type = "button";
    row.setAttribute("aria-haspopup","dialog");
    const symbol = d.version === "Web" ? (/iPhone|Android|iPad/i.test(d.name) ? "phone" : "web") : "laptop";
    const desc = d.current ? "网页版 · 当前浏览器" : "上次活动 " + date(d.seen,true);
    row.append(tile(symbol,d.current?"current":""),copy(d.name,desc));
    if (d.current) row.append(text("span","本机","badge"));
    row.append(icon("next"));
    row.onclick = () => deviceDetails(d);
    return row;
  }
  function syncTitle(sync) {
    return !sync.linked ? "尚未关联保险箱" : !sync.revision ? "等待首次同步" : "云端已有备份";
  }
  function render(data) {
    const first = current()?.id !== data.devices.find(d => d.current)?.id;
    if (first) {
      dialog.close();
      email.value = "";
      step();
      el("account").classList.add("appear");
    }
    account = data;
    const {sync,devices,events} = data;
    document.body.classList.add("signed");
    el("welcome").hidden = true;
    el("account").hidden = false;
    el("mail").textContent = data.email;
    el("manage").hidden = !data.admin;
    if (location.search==="?admin") {
      if (data.admin) { location.replace("/admin"); return; }
      history.replaceState(null,"","/");
      toast("此账号没有管理权限。");
    }
    el("capacity").hidden = !data.quota;
    if (data.quota) {
      const {usedBytes,limitBytes}=data.quota;
      el("spaceBar").max = Math.max(1,limitBytes);
      el("spaceBar").value = limitBytes ? Math.min(usedBytes,limitBytes) : 1;
      el("spaceValue").textContent = size(usedBytes)+" / "+size(limitBytes)+(usedBytes>=limitBytes ? " · 已达上限" : "");
      el("spaceBar").setAttribute("aria-valuetext",el("spaceValue").textContent);
    }
    el("syncTitle").textContent = syncTitle(sync);
    el("syncInfo").textContent = !sync.linked ? "在桌面版中关联本机保险箱" :
      !sync.revision ? "请在桌面版确认同步范围" : "上次更新 " + date(sync.updated,true) + " · " + size(sync.bytes);
    el("detail").firstElementChild.textContent = sync.revision ? "同步详情" : "如何同步";
    el("syncTitle").parentElement.classList.toggle("complete",!!sync.linked && sync.revision > 0);
    el("devices").replaceChildren(...devices.map(device));
    el("count").textContent = devices.length;
    el("others").hidden = devices.length < 2;
    el("events").replaceChildren(...events.slice(0,3).map(activity));
    el("events").parentElement.hidden = !events.length;
    el("more").hidden = events.length <= 3;
    clearTimeout(expiryTimer);
    // Use the server's lifetime, independent of the phone's clock.
    expiryTimer = setTimeout(() => {
      signOut();
      toast("登录已到期，请重新登录。");
    }, Math.max(1000, data.expiresIn * 1000));
  }
  function signOut() {
    account = null;
    clearTimeout(expiryTimer);
    dialog.close();
    clearDialog();
    el("account").hidden = true;
    el("manage").hidden = el("capacity").hidden = true;
    el("spaceValue").textContent = "";
    el("spaceBar").value = 0;
    el("spaceBar").max = 1;
    el("spaceBar").removeAttribute("aria-valuetext");
    document.body.classList.remove("signed");
    el("welcome").hidden = false;
    for (const id of ["mail","devices","events","syncTitle","syncInfo","count"]) el(id).replaceChildren();
    email.value = "";
    step();
  }
  async function read() {
    const reconnecting = !connected;
    const result = await api("overview");
    service = result.service;
    lastRead = Date.now();
    if (result.signedIn) render(result);
    else {
      if (account) signOut();
      if (!service.email) showError("邮件登录暂不可用，请稍后重试。");
      else if (!challenge || reconnecting) showError();
    }
    online();
  }
  function refresh(notify = false) {
    return run(el("refresh"), async () => {
      await read();
      if (notify && account) toast("账号信息已更新");
    });
  }
  el("refresh").onclick = () => refresh(true);
  el("retry").onclick = () => refresh();
  window.addEventListener("online", () => refresh());
  window.addEventListener("offline", () => { connected = false; online(); controls(); });
  window.addEventListener("pagehide", () => {
    if (account) { signOut(); document.body.classList.add("loading"); }
  });
  window.addEventListener("pageshow", e => { if (e.persisted) refresh(); });
  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "visible" && (!connected || account || Date.now()-lastRead>30000)) refresh();
  });
  if (channel) channel.onmessage = () => refresh();

  function clearDialog() {
    content.replaceChildren();
    actions.replaceChildren();
    el("title").textContent = "";
    el("dialogMessage").hidden = true;
    el("dialogMessage").textContent = "";
  }
  function open(title) {
    clearDialog();
    el("title").textContent = title;
    if (!dialog.open) dialog.showModal();
    dialog.scrollTop = 0;
    el("close").focus({preventScroll:true});
  }
  function action(label,fn,cls="primary") {
    const button = text("button",label,cls);
    button.type = "button";
    button.onclick = () => fn(button);
    button.disabled = busy;
    actions.append(button);
    return button;
  }
  function facts(entries) {
    const dl = text("dl");
    for (const [name,value] of entries) {
      const pair = text("div");
      pair.append(text("dt",name),text("dd",value));
      dl.append(pair);
    }
    content.append(dl);
  }
  const paragraph = message => content.append(text("p",message));
  const heading = title => content.append(text("h3",title));
  el("close").onclick = () => dialog.close();
  dialog.addEventListener("close", () => { if (!dialog.open) clearDialog(); });
  dialog.onclick = e => {
    if (e.target !== dialog) return;
    const r = dialog.getBoundingClientRect();
    if (e.clientX<r.left || e.clientX>r.right || e.clientY<r.top || e.clientY>r.bottom) dialog.close();
  };
  function mutate(button,path,payload,message) {
    showError();
    run(button,async () => {
      const result = await api(path,payload);
      dialog.close();
      channel?.postMessage("changed");
      if (path === "logout") {
        signOut();
        el("heading").focus({preventScroll:true});
      } else await read();
      toast(typeof message === "function" ? message(result) : message);
    });
  }
  function confirm(title,description,label,path,payload,message) {
    open(title);
    paragraph(description);
    action(label, button => mutate(button,path,payload,message),"primary danger");
    action("取消", () => dialog.close(),"secondary");
  }
  function rename(d) {
    open("修改设备名称");
    const label = text("label","当前浏览器");
    label.htmlFor = "name";
    const field = text("div",undefined,"field"), name = text("input");
    name.id = "name";
    name.maxLength = 64;
    name.autocomplete = "off";
    name.value = d.name;
    field.append(name);
    content.append(label,field);
    const save = action("保存",button => {
      if (!name.value.trim()) { showError("请输入设备名称。"); name.focus(); return; }
      mutate(button,"rename",{name:name.value.trim()},"已更新设备名称");
    });
    name.onkeydown = e => { if (e.key === "Enter" && !e.isComposing) save.click(); };
    name.focus();
    name.select();
  }
  function deviceDetails(d) {
    open(d.current ? "当前设备" : "设备详情");
    facts([["设备名称",d.name],["客户端",d.version === "Web" ? "网页版" : d.version || "桌面版"],
      ["登录时间",date(d.created)],["上次活动",date(d.seen)],["登录到期",date(d.expires)]]);
    if (d.current) action("修改设备名称",() => rename(d));
    else action("退出此设备",() => confirm("退出此设备？",
      "「" + d.name + "」将无法继续访问此账号。已保存在设备上的本机文件会保留。",
      "确认退出","revoke",{id:d.id},"已退出指定设备"),"primary danger");
  }
  el("others").onclick = () => confirm("退出其他设备？",
    "仅保留此浏览器的登录。其他设备需要重新登录才能继续同步，本机文件会保留。",
    "退出其他设备","revoke-others",{},r => "已退出 " + r.count + " 台设备");
  el("logout").onclick = () => confirm("退出登录？","仅退出此浏览器，其他设备可以继续使用。",
    "退出登录","logout",{},"已退出登录");
  el("more").onclick = () => {
    open("最近活动");
    content.append(...account.events.map(activity));
    paragraph("最多显示最近 20 条活动，时间按当前设备的时区显示。");
  };
  el("detail").onclick = () => {
    open("云端同步");
    const sync = account.sync;
    if (account.quota) {
      const {usedBytes,limitBytes}=account.quota;
      facts([["已用空间",size(usedBytes)],["总额度",size(limitBytes)],["剩余空间",size(Math.max(0,limitBytes-usedBytes))]]);
      paragraph("用量包括加密文件、保留的版本和未完成的上传。相同分片只计一次。达到额度后仍可下载已有资料。");
    }
    facts([["同步状态",syncTitle(sync)],...(sync.updated ? [
      ["上次更新",date(sync.updated)],["云端版本",String(sync.revision)],["加密数据大小",size(sync.bytes)]
    ] : [])]);
    if (sync.updated) paragraph("这里显示最近一次完整提交的云端记录。未完成的上传和本机尚未同步的更改不计入其中。");
    heading("在桌面版中同步");
    const official = ["id.stealthworkspace.win","sync.stealthworkspace.win","stealth-cloud-sync.canonliuliang-cloud.workers.dev"].includes(location.host);
    const endpoint = official ? "https://sync.stealthworkspace.win" : location.origin;
    paragraph(official ? "在桌面版 RC4.2.0 或更高版本中，使用相同邮箱登录。旧版服务的资料与此账号分开保存。"
      : "在桌面版登录时打开「服务器设置」，填入下方地址，然后使用相同的邮箱登录。");
    paragraph("验证保险箱后，确认要同步的数据范围。");
    content.append(text("code",endpoint));
    if (navigator.clipboard?.writeText) action("复制服务器地址",async button => {
      try { await navigator.clipboard.writeText(endpoint); button.textContent = "已复制"; }
      catch { showError("请长按或选中地址进行复制。"); }
    });
  };
  el("privacy").onclick = () => {
    open("账号与保险箱");
    heading("邮箱验证码用于登录");
    paragraph("首次验证会创建 Stealth 账号。验证码 5 分钟内有效。此浏览器的登录最多保留 12 小时，可随时在设备列表中退出。");
    heading("保险箱由主密码保护");
    paragraph("网页只显示同步摘要、登录设备和最近活动。查看或恢复加密资料需要在桌面版验证原主密码，请勿在网页输入主密码。");
  };
  el("status").onclick = () => {
    open("服务状态");
    facts([["账号服务",connected ? "已连接" : "未连接"],
      ["邮件登录",!service ? "尚未确认" : !service.email ? "未启用" : service.test ? "测试中" : "已配置"],
      ["安全验证",!service ? "尚未确认" : service.humanVerification ? "发码前验证" : "未启用"],
      ["云端存储",service?.storage || "尚未确认"]]);
    if (service?.test) paragraph("当前使用 Resend 测试发件地址，仅向该服务的注册邮箱发送验证码。");
    if (lastRead) paragraph("上次检查 " + date(lastRead));
    action("重新检查",() => { dialog.close(); refresh(true); });
  };
  refresh();
})();
`;
