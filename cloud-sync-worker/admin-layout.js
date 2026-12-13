import { icon,mark,sprite } from "./account-layout.js";

const contour=Array.from({length:18},(_,i)=>
  '<path d="M'+(15+i*5)+' 210 C'+(80+i*4)+' 120 '+(150-i*3)+' 155 190 '+(90-i*6)+' S240 '+(i*6)+' 281 -28"/>'
).join("");

export const adminMarkup=`<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
  <meta name="color-scheme" content="light dark">
  <title>用户与云空间 · Stealth 管理后台</title>
  <link rel="icon" href="/account/brand.svg" type="image/svg+xml">
  <link rel="stylesheet" href="/account/app.css">
  <link rel="stylesheet" href="/account/admin.css">
  <script src="/account/admin.js" defer></script>
</head>
<body class="signed admin">
${sprite}
<header class="top">
  <div class="brand">${mark}Stealth<span>管理后台</span></div>
</header>
<section id="gate" aria-labelledby="loginTitle">
  <div class="gate-box">
    <div class="gate-art" aria-hidden="true">
      <svg viewBox="0 0 400 136" fill="none">
        <defs>
          <linearGradient id="metal" x2="1" y2="1"><stop stop-color="#94eee3"/><stop offset=".46" stop-color="#28baa3"/><stop offset="1" stop-color="#046354"/></linearGradient>
          <linearGradient id="face" x2=".85" y2="1"><stop stop-color="#3ec5a7"/><stop offset="1" stop-color="#00695d"/></linearGradient>
          <linearGradient id="side" x2="1" y2="0"><stop stop-color="#006358"/><stop offset="1" stop-color="#088070"/></linearGradient>
          <linearGradient id="ribbon"><stop stop-color="#58aeec" stop-opacity="0"/><stop offset=".5" stop-color="#2fbc9f"/><stop offset="1" stop-color="#32a5ab" stop-opacity="0"/></linearGradient>
        </defs>
        <g stroke="url(#ribbon)" opacity=".38">${Array.from({length:17},(_,i)=>'<path d="M0 '+(26+i*3)+'C115 '+(127+i*2)+' 242 '+(81-i*4)+' 400 '+(34+i*4)+'"/>').join("")}</g>
        <g class="lock-art">
          <path d="M174 70V47a26 26 0 0 1 52 0v23" stroke="url(#metal)" stroke-width="12" stroke-linecap="round"/>
          <path d="M170 55v-8a30 30 0 0 1 52-20" stroke="#fff" stroke-opacity=".58" stroke-width="1.8"/>
          <rect x="160" y="54" width="82" height="65" rx="17" fill="url(#side)"/>
          <rect x="158" y="52" width="80" height="64" rx="16" fill="url(#face)" stroke="#81e6d3" stroke-width="1.5"/>
          <path d="M159 68q0-15 16-15h46q14 0 16 14c-27-2-45 20-78 13z" fill="white" fill-opacity=".13"/>
          <path d="M194 85a8.5 8.5 0 1 1 8 0l2 10q0 3-3 3h-6q-3 0-3-3z" fill="#edfffa"/>
        </g>
      </svg>
    </div>
    <div class="gate-inner">
      <h1 id="loginTitle">管理员登录</h1>
      <div class="step-track" aria-hidden="true"><i></i><i></i></div>
      <form id="loginForm" autocomplete="off" novalidate>
        <div id="firstStep">
          <div class="step-label"><label for="passOne">第一道密码</label><span>1 / 2</span></div>
          <div class="field">${icon("lock")}<input id="passOne" type="password" required maxlength="160" autocomplete="off" enterkeyhint="next" placeholder="输入管理密码" autocapitalize="off" spellcheck="false"></div>
        </div>
        <div id="secondStep" hidden>
          <div class="step-label"><label for="passTwo">第二道密码</label><span>2 / 2</span></div>
          <div class="field">${icon("shield")}<input id="passTwo" type="password" required maxlength="6" inputmode="numeric" pattern="[0-9]{6}" autocomplete="off" enterkeyhint="go" placeholder="输入 6 位数字密码" autocapitalize="off" spellcheck="false"></div>
        </div>
        <p id="loginError" class="message" role="alert" hidden></p>
        <div id="checkPanel" hidden><div id="checkFrame"></div><button id="cancelCheck" type="button" class="link">取消验证</button></div>
        <button type="submit" class="primary" id="proceed"><span id="proceedText">下一步</span>${icon("arrow")}</button>
        <button type="button" id="previous" class="link" hidden>${icon("back")}重新输入第一道密码</button>
      </form>
      <noscript>请启用 JavaScript 后刷新页面。</noscript>
    </div>
  </div>
  <p class="gate-note">${icon("shield")}仅限管理员使用 · 登录 15 分钟后自动锁定</p>
</section>
<main id="console" hidden>
  <div class="bar">
    <h1 id="consoleTitle" tabindex="-1">用户与云空间</h1>
    <div class="tools">
      <button id="history" class="quiet" disabled>${icon("time")}调整记录</button>
      <button id="refresh" class="circle" aria-label="刷新数据" title="刷新数据">${icon("refresh")}</button>
    </div>
  </div>
  <p id="state" role="status">正在读取用量…</p>
  <div id="dashboard" hidden>
    <section class="metrics" aria-label="存储概览">
      <div class="policy">
        <svg viewBox="0 0 270 180" fill="none" stroke="currentColor" aria-hidden="true">${contour}</svg>
        <h2>每人默认额度</h2>
        <strong id="defaultBytes"></strong>
        <button id="editDefault">${icon("edit")}调整默认额度</button>
      </div>
      <div>
        <h2>${icon("person")}账号总数</h2>
        <strong id="total"></strong>
        <p id="verified"></p>
      </div>
      <div>
        <h2>${icon("cloud")}已用云空间</h2>
        <strong id="used"></strong>
        <button class="link" id="explain">用量怎么算${icon("info")}</button>
      </div>
    </section>
    <section class="directory" aria-label="账号列表">
      <div class="row-controls">
        <div class="filters" role="group" aria-label="筛选账号">
          <button data-filter="all" aria-pressed="true">全部<span id="allCount"></span></button>
          <button data-filter="custom" aria-pressed="false">单独设置<span id="customCount"></span></button>
          <button data-filter="full" aria-pressed="false">已达上限<span id="fullCount"></span></button>
        </div>
        <form id="search" role="search" class="field">
          <input type="search" id="query" placeholder="输入完整邮箱或编号" aria-label="输入完整邮箱或编号" maxlength="254" spellcheck="false" autocomplete="off" autocapitalize="off">
          <button type="button" id="clear" aria-label="清空搜索" hidden>${icon("close")}</button>
          <button type="submit" aria-label="搜索账号"><svg class="icon" aria-hidden="true" viewBox="0 0 24 24"><circle cx="10.5" cy="10.5" r="7"/><path d="m16 16 5 5"/></svg></button>
        </form>
      </div>
      <div class="labels entry" aria-hidden="true"><span>账号</span><span>已用空间 / 额度</span><span>账号状态</span><span>额度来源</span><span></span></div>
      <div id="users" role="list"></div>
      <div id="empty" hidden><p>没有符合条件的账号</p><button class="link" id="reset">查看全部账号</button></div>
      <div class="pagination">
        <span id="range" aria-live="polite"></span>
        <div id="nav"><button id="prev" class="quiet">上一页</button><button id="next" class="quiet">下一页</button></div>
      </div>
    </section>
    <div class="foot"><span id="owner" dir="auto"></span>
      <div class="tools"><button id="changeKey" class="quiet">${icon("lock")}更改管理密码</button><button id="logout" class="quiet">${icon("logOut")}退出登录</button></div>
    </div>
  </div>
</main>
<dialog id="dialog" aria-labelledby="title">
  <div class="dialog-head"><h2 id="title"></h2><button id="close" class="circle" aria-label="关闭">${icon("close")}</button></div>
  <div id="content"></div>
  <p class="message" id="dialogMessage" role="alert" hidden></p>
  <div id="actions"></div>
</dialog>
<div id="toast" role="status" hidden></div>
</body></html>`;

export const adminStyles=String.raw`
body.admin { background:radial-gradient(ellipse 66% 60% at 8% -10%,var(--mist),transparent),radial-gradient(ellipse 70% 65% at 100% 0%,var(--sky),transparent),var(--bg) }
.admin .top,.admin main { width:min(100% - 72px,1080px); overflow:visible }
.admin .brand span { font-size:15px; letter-spacing:0; color:var(--muted); font-weight:500; border-left:1px solid var(--stroke); padding-left:16px; margin-left:8px }
#gate { width:min(calc(100% - 32px),408px); margin:auto; padding:24px 0 clamp(28px,9vh,96px) }
.gate-box { overflow:hidden; border-radius:28px; border:1px solid var(--line); background:var(--surface); box-shadow:0 20px 60px #1649400e,0 3px 10px #0d474908 }
.gate-art { background:radial-gradient(ellipse at 49% 2%,var(--mist),transparent 72%),linear-gradient(180deg,var(--soft),transparent); padding-top:15px }
.gate-art svg { width:100%; height:auto; display:block }
.lock-art { filter:drop-shadow(0 8px 8px #00564926) }
.gate-inner { padding:0 clamp(20px,7.6vw,38px) 32px }
.gate-inner h1 { text-align:center; font-size:25px; margin:8px 0 20px; letter-spacing:.015em }
.step-track,.step-label,.gate-note { display:flex; align-items:center }
.step-track { gap:5px; margin:0 auto 24px; width:54px }
.step-track i { height:4px; border-radius:4px; background:var(--stroke); flex:1 }
.step-track i:first-child,#gate.next .step-track i { background:var(--accent) }
.step-label { justify-content:space-between; color:var(--muted); font-size:13px; margin-bottom:9px }
.step-label label { color:var(--ink); margin:0 }
#passTwo:not(:placeholder-shown) { letter-spacing:.42em }
.gate-note { color:var(--muted); justify-content:center; font-size:13px; gap:6px; text-align:center; margin-top:21px; text-wrap:balance }
.gate-note .icon { width:16px; height:16px }
#previous { display:flex; margin:10px auto -12px; font-weight:500; font-size:13px; gap:4px }
#previous .icon { width:16px }
@media (prefers-reduced-motion:no-preference) {
  #secondStep:not([hidden]),#firstStep:not([hidden]),#console:not([hidden]) { animation:gateIn .18s var(--ease) both }
  @keyframes gateIn { from { opacity:.15; transform:translateY(5px) } to { opacity:1; transform:none } }
}
@media (max-height:660px) {
  #gate { padding:6px 0 18px }
  .gate-art svg { height:82px }
  .gate-inner h1 { margin-bottom:12px; font-size:23px }
  .step-track { margin-bottom:17px }
  .gate-note { margin-top:12px }
}
@media (max-height:440px) { .gate-art,.gate-note { display:none } .gate-inner { padding-block:12px 20px } }
.bar,.tools,.metrics h2,.entry,.row-controls,.filters,.pagination,.foot,.name,.unit,.pct,.presets,.audit { display:flex; align-items:center; gap:10px }
.bar,.pagination,.foot,.row-controls,.unit,.pct,.audit { justify-content:space-between }
.bar { margin:20px 0 24px }
.tools { gap:12px }
#refresh { background:var(--surface); border:1px solid var(--line); color:var(--green) }
#state,#empty { color:var(--muted); padding:42px 10px; text-align:center }
.metrics,.directory { background:var(--surface); border-radius:23px; box-shadow:var(--shadow); border:1px solid var(--line) }
.metrics { display:grid; grid-template-columns:1.18fr 1fr 1fr; align-items:center; padding:8px }
.metrics>div { min-width:0; padding:6px 12% }
.metrics>div:last-child { border-left:1px solid var(--line) }
.metrics h2 { color:var(--muted); font-size:15px; font-weight:500; gap:7px }
.metrics .icon { color:var(--green) }
.metrics strong { display:block; font-size:clamp(28px,3vw,38px); letter-spacing:-.03em; font-weight:650; line-height:1.2; margin:10px 0 12px; font-variant-numeric:tabular-nums; overflow-wrap:anywhere }
.metrics p,.metrics .link { font-size:13px; min-height:32px; display:flex; align-items:center; gap:5px }
.metrics p { color:var(--muted) }
#explain .icon { width:16px }
.metrics .policy { position:relative; isolation:isolate; background:linear-gradient(118deg,#004d46,#037367 75%,#0a9081); color:white; padding:22px 26px; overflow:hidden; border-radius:17px }
.policy h2 { color:#defaf4 }
.policy>svg { position:absolute; right:-3%; bottom:0; height:104%; opacity:.25; color:#92ffe0; z-index:-1 }
#editDefault { border-radius:10px; padding:0 12px; min-height:35px; gap:6px; font-size:13px; font-weight:550; background:#ffffff24; border:1px solid #ffffff2e }
#editDefault:focus-visible { outline-color:white }
#editDefault .icon { width:16px; color:inherit }
.directory { margin-top:22px }
.row-controls { padding:21px 24px }
.filters { gap:3px; padding:4px; background:var(--soft); border-radius:13px }
.filters button { min-height:35px; font-size:14px; padding:0 14px; color:var(--muted); font-weight:500; border-radius:10px; white-space:nowrap }
.filters button[aria-pressed=true] { color:var(--green); font-weight:650; background:var(--surface); box-shadow:0 1px 5px #183e4817 }
.filters span { font-size:12px; font-variant-numeric:tabular-nums }
#search { gap:1px; height:43px; padding:0 4px 0 13px; max-width:288px; border-radius:13px }
#query { font-size:15px }
#query::-webkit-search-cancel-button { display:none }
#search button { height:36px; width:36px; border-radius:9px }
.entry { display:grid; grid-template-columns:minmax(0,1.4fr) minmax(0,1.12fr) minmax(106px,.86fr) minmax(74px,.5fr) 75px; gap:24px; padding:20px 26px; font-size:14px; border-bottom:1px solid var(--line) }
.labels { color:var(--muted); font-size:13px; padding-block:10px; background:color-mix(in srgb,var(--soft) 59%,transparent) }
.name,.name>div,.name strong,.amount { min-width:0 }
.name .tile { font-weight:600; color:var(--green); background:var(--tint); width:40px; height:40px; border-radius:50% }
.name strong { display:block; font-weight:600; overflow:hidden; white-space:nowrap; text-overflow:ellipsis; font-size:15px; unicode-bidi:plaintext }
.entry small { display:block; font-size:12px; color:var(--muted); margin-top:4px }
.name small { letter-spacing:.01em; font-variant-numeric:tabular-nums }
.name .badge { margin-left:6px; padding:2px 6px; border-radius:5px }
.pct { font-size:13px; gap:4px; flex-wrap:wrap; font-variant-numeric:tabular-nums }
.pct span+span { color:var(--muted) }
.amount progress { display:block; width:100%; height:6px; border:0; border-radius:6px; overflow:hidden; margin-top:8px; appearance:none; background:var(--soft); accent-color:var(--accent) }
.amount progress::-webkit-progress-bar { background:var(--soft) }
.amount progress::-webkit-progress-value { background:var(--accent); border-radius:6px }
.amount progress::-moz-progress-bar { background:var(--accent) }
.amount.full { --accent:var(--error); color:var(--error) }
.source { color:var(--muted); font-size:13px }
.custom { color:var(--green); font-weight:550 }
.modify { background:var(--soft); color:var(--green); border-radius:10px; font-weight:600; min-height:38px; font-size:14px }
.pagination,.foot { min-height:58px; padding:4px 26px; font-size:13px; color:var(--muted) }
.foot { padding:8px 6px 24px; overflow-wrap:anywhere; flex-wrap:wrap }
#content .secret-row { margin:13px 0 0; display:block }
#content .secret-row .field { margin-top:5px; height:46px }
#content .secret-row input { font-weight:400; letter-spacing:.12em }
#content .secret-row input::placeholder { letter-spacing:0 }
#content .secret-row:focus-within { color:var(--green) }
@media (max-width:529px) { .foot .tools { width:100%; justify-content:space-between } }
.foot button { flex:none }
.pagination button { padding-inline:12px }
#content .sub { margin:0 0 17px; color:var(--muted); font-size:14px }
#content .target { font-size:16px; color:var(--ink); font-weight:600 }
#content .warn { color:var(--error); font-size:14px }
#content .presets { flex-wrap:wrap; gap:7px; margin-block:11px }
.presets button { flex:1; border-radius:10px; background:var(--soft); color:var(--muted); white-space:nowrap; padding:0 9px; min-height:36px; font-size:13px; font-weight:500 }
.presets button[aria-pressed=true] { color:var(--green); background:var(--tint); box-shadow:inset 0 0 0 1px var(--accent) }
#amount { font-size:22px; font-weight:600; font-variant-numeric:tabular-nums }
#content .explanation { font-size:13px; margin-top:8px }
.audit { padding:14px 0; font-size:14px; flex-wrap:wrap }
.audit+.audit { border-top:1px solid var(--line) }
.audit small { display:block; color:var(--muted); margin-top:4px }
.audit strong { font-weight:550; font-size:14px; color:var(--green) }
@media (hover:hover) {
  #editDefault:hover { background:#ffffff36 }
  .modify:hover,.presets button:hover,#search button:hover,.quiet:hover { background:var(--tint); color:var(--green) }
  .entry[role=listitem]:hover { background:color-mix(in srgb,var(--soft) 42%,transparent) }
}
@media (max-width:930px) {
  .admin .top,.admin main { width:calc(100% - 42px) }
  .entry { gap:14px; padding-inline:18px }
  .metrics>div { padding-inline:9% }
  .filters button { padding-inline:10px }
  .row-controls { padding:17px }
  .name .tile { display:none }
}
@media (max-width:759px) {
  .admin .top,.admin main { width:calc(100% - 32px) }
  .admin .top { padding:16px 0 }
  .admin .brand { font-size:20px }
  .admin .brand span { padding-left:10px; margin-left:2px; font-size:13px }
  .admin .quiet { font-size:13px; gap:4px; padding:0 4px }
  .bar { margin:12px 0 16px }
  .bar h1 { font-size:24px }
  .tools { gap:6px }
  .metrics { grid-template-columns:repeat(2,minmax(0,1fr)); row-gap:15px }
  .metrics>div { padding:3px 10% 5px }
  .metrics h2 { font-size:13px; gap:5px }
  .metrics h2 .icon { width:17px }
  .metrics strong { margin:5px 0 2px; font-size:25px }
  .metrics .policy { grid-column:1/-1; padding:18px 20px; display:grid; grid-template-columns:1fr auto; column-gap:7px; align-items:center }
  .policy strong { font-size:30px }
  #editDefault { grid-area:1/2/3/3; min-height:40px; padding-inline:10px }
  .metrics p,.metrics .link { font-size:12px; min-height:34px }
  .directory { margin-top:15px }
  .row-controls { flex-direction:column-reverse; padding:15px; align-items:stretch }
  #search { max-width:none }
  #query { font-size:16px }
  .filters { justify-content:space-between }
  .filters button { font-size:13px; gap:5px; padding:0 5px; flex:auto }
  .entry { grid-template-columns:minmax(0,1fr) auto; gap:12px 16px; border:0; border-top:1px solid var(--line); padding:18px }
  .labels { display:none }
  .name .tile { display:grid }
  .name strong { font-size:14px }
  .entry small { font-size:11px }
  .modify { grid-area:1/2; padding:0 15px; min-height:40px }
  .amount { grid-area:3/1/4/3 }
  .activity-state { font-size:12px; color:var(--muted) }
  .activity-state small { display:inline; margin-left:8px; font-size:12px }
  .source { text-align:right; font-size:12px }
  .pagination { border-top:1px solid var(--line); padding:3px 18px; min-height:48px }
  #nav button { padding-inline:8px }
}
@media (max-width:395px) {
  .admin .top,.admin main { width:calc(100% - 24px) }
  .bar h1 { font-size:21px }
  #history .icon,.name .tile { display:none }
  .filters button { font-size:12px; gap:4px; padding:0 4px }
  .row-controls { padding:12px }
  .metrics>div { padding-inline:10px }
  .metrics>div:not(.policy) strong { font-size:clamp(19px,5.9vw,23px) }
  .metrics .policy { padding-inline:14px }
  .policy strong { font-size:26px }
  #editDefault { font-size:12px }
  .entry { padding:16px 13px; gap:12px 9px }
  .modify { padding-inline:12px }
}
@media (forced-colors:active) {
  .filters button[aria-pressed=true],.policy,.modify,.presets button { border:1px solid ButtonText }
  .policy h2,.policy strong { color:CanvasText }
}
`;
