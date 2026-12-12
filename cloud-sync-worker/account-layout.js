// All artwork is first-party SVG. No external resources or fonts on the sign-in page.
const icons = {
  mail: '<rect x="2.5" y="4.5" width="19" height="15" rx="3"/><path d="m3.5 6 7 5.4a2.5 2.5 0 0 0 3 0l7-5.4"/>',
  arrow: '<path d="M4 12h15m-6-6 6 6-6 6"/>',
  back: '<path d="M20 12H5m6-6-6 6 6 6"/>',
  next: '<path d="m9 5 7 7-7 7"/>',
  lock: '<rect x="4.5" y="10" width="15" height="11" rx="3"/><path d="M7.5 10V7a4.5 4.5 0 0 1 9 0v3M12 14v3"/>',
  cloud: '<path d="M7 18.5H6a4.7 4.7 0 0 1-.2-9.4A6.5 6.5 0 0 1 18.6 10a4.3 4.3 0 0 1-.8 8.5H7Z"/>',
  check: '<path d="m5 12 4.5 4.5L19 7"/>',
  shield: '<path d="M12 2 3.8 5v6.5c0 4.5 4.4 8.5 8.2 10.5 3.8-2 8.2-6 8.2-10.5V5L12 2Z"/><path d="m8.5 11.5 2.5 2.6 4.8-5"/>',
  info: '<circle cx="12" cy="12" r="9"/><path d="M11.4 11h.9v5m-.2-9h.1"/>',
  phone: '<rect x="5.5" y="1.8" width="13" height="20.4" rx="3"/><path d="M10.5 18.8h3"/>',
  laptop: '<path d="M4 16V6.5C4 5 5 4 6.5 4h11C19 4 20 5 20 6.5V16m-16 0h16l2 3a1 1 0 0 1-1 1H3a1 1 0 0 1-1-1Z"/>',
  screen: '<rect x="2" y="3.5" width="20" height="14" rx="2.5"/><path d="M8 21h8m-4-3.5V21"/>',
  web: '<rect x="2" y="3.5" width="20" height="17" rx="3"/><path d="M2.5 9h19M6 6.3h.1m3.4 0h.1"/>',
  logIn: '<path d="M10 4h7a3 3 0 0 1 3 3v10a3 3 0 0 1-3 3h-7M3 12h11M9 7l5 5-5 5"/>',
  logOut: '<path d="M12 4H6a3 3 0 0 0-3 3v10a3 3 0 0 0 3 3h6m-3-8h12m-5-5 5 5-5 5"/>',
  edit: '<path d="m15 5 4 4M4 20l5-.9 12-12a2.2 2.2 0 0 0 0-3.1l-1-1a2.2 2.2 0 0 0-3.1 0l-12 12Z"/>',
  close: '<path d="m6 6 12 12M6 18 18 6"/>',
  refresh: '<path d="M20 10a8 8 0 0 0-14-3L3.5 10M3.5 5v5h5M4 14a8 8 0 0 0 14 3l2.5-3m0 5v-5h-5"/>',
  time: '<circle cx="12" cy="12" r="9"/><path d="M12 6.8V12l3.2 2.1"/>',
  person: '<circle cx="12" cy="8" r="4"/><path d="M4.5 20c.6-4 3.5-6 7.5-6s6.9 2 7.5 6"/>',
  warning: '<path d="M10.3 4a2 2 0 0 1 3.4 0l8 14a2 2 0 0 1-1.7 3H4a2 2 0 0 1-1.7-3Z"/><path d="M12 9v5m0 3.5v.1"/>',
  stack: '<path d="m12 3 10 5-10 5L2 8l10-5ZM2 12l10 5 10-5M2 16l10 5 10-5"/>'
};
const sprite = '<svg class="sprite" aria-hidden="true" width="0" height="0">' +
  Object.entries(icons).map(([name,shapes])=>'<symbol id="i-'+name+'" viewBox="0 0 24 24">'+shapes+'</symbol>').join("") + '</svg>';
function icon(name) {
  return '<svg class="icon" aria-hidden="true"><use href="#i-'+name+'"></use></svg>';
}

export const mark = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 36 40" fill="none" aria-hidden="true">
  <defs><linearGradient id="mark" x2=".6" y2="1"><stop stop-color="#20cbc2"/><stop offset="1" stop-color="#047a6b"/></linearGradient></defs>
  <path d="M17 1Q18 .6 19 1L33 6q2 .8 2 3v9q0 13-17 21Q1 31 1 18V9q0-2.2 2-3Z" fill="url(#mark)"/>
  <path d="m18 1 15 5q2 .8 2 3v9q0 13-17 21Z" fill="#00524d" opacity=".26"/>
  <path d="m10 19 5.7 5.6L26 14" stroke="#fff" stroke-width="3.5" stroke-linecap="round" stroke-linejoin="round"/>
</svg>`;

// The two families of curves share a horizon with the glass shield.
function waveLayer() {
  let paths="";
  for(let i=0;i<18;i++) {
    paths+='<path d="M-15 '+(108+i*4.7)+' C155 '+(38+i*8)+' 245 '+(337-i*4)+' 425 '+(210+i*1.7)+' S660 '+(40+i*10)+' 815 '+(130+i*5.6)+'"/>';
  }
  return '<svg class="waves" aria-hidden="true" viewBox="0 0 800 350" fill="none" preserveAspectRatio="none"><defs><linearGradient id="wave"><stop stop-color="#44c9b5" stop-opacity=".1"/><stop offset=".21" stop-color="#51bdae"/><stop offset=".53" stop-color="#5fccce" stop-opacity=".2"/><stop offset=".79" stop-color="#68a3e1"/><stop offset="1" stop-color="#91b5ff" stop-opacity=".1"/></linearGradient></defs><g stroke="url(#wave)" stroke-width=".85">'+paths+'</g></svg>';
}

const shield=`<svg class="shield-art" viewBox="0 0 360 258" fill="none" aria-hidden="true">
 <defs>
  <linearGradient id="rim" x1="0" y1="0" x2=".93" y2="1">
    <stop stop-color="#faffff"/><stop offset=".28" stop-color="#a6f1e3"/><stop offset=".61" stop-color="#01af9a"/><stop offset=".84" stop-color="#006c6b"/><stop offset="1" stop-color="#46d0cc"/>
  </linearGradient>
  <linearGradient id="face" x1=".13" y1=".03" x2=".88" y2=".97">
    <stop stop-color="#78e4cf"/><stop offset=".34" stop-color="#19b9a5"/><stop offset=".68" stop-color="#008a7e"/><stop offset="1" stop-color="#005e60"/>
  </linearGradient>
  <linearGradient id="fold" x1=".83" y1="0" x2=".12" y2="1">
    <stop stop-color="#6ddbd5"/><stop offset=".32" stop-color="#16b7ad"/><stop offset=".85" stop-color="#025955"/>
  </linearGradient>
  <linearGradient id="sheen" x2=".28" y2="1">
    <stop stop-color="#fff" stop-opacity=".7"/><stop offset=".34" stop-color="#fff" stop-opacity=".16"/><stop offset="1" stop-color="#fff" stop-opacity="0"/>
  </linearGradient>
  <linearGradient id="edge" x1=".13" y1=".12" x2=".91" y2=".93">
    <stop stop-color="white"/><stop offset=".47" stop-color="#befffe"/><stop offset="1" stop-color="#00877c"/>
  </linearGradient>
  <linearGradient id="back" x1=".1" x2=".9" y2="1">
    <stop stop-color="#a0eae1" stop-opacity=".36"/><stop offset=".5" stop-color="#faffff" stop-opacity=".52"/><stop offset="1" stop-color="#65b1dc" stop-opacity=".34"/>
  </linearGradient>
  <radialGradient id="foot"><stop stop-color="#078e86" stop-opacity=".32"/><stop offset="1" stop-color="#048a82" stop-opacity="0"/></radialGradient>
  <path id="outline" d="M173 35Q180 32 187 35L242 55Q250 58 250 67V112C250 154 222 183 185 202Q180 204.6 175 202C138 183 110 154 110 112V67Q110 58 118 55Z"/>
  <path id="tick" d="m150 115 21 21 40-44"/>
  <path id="glint" d="M0-10Q1-1 9 0Q1 1 0 10Q-1 1-9 0Q-1-1 0-10"/>
 </defs>
 <ellipse cx="180" cy="222" rx="97" ry="14" fill="url(#foot)"/>
 <ellipse cx="180" cy="222" rx="116" ry="18" stroke="#49bcb5" stroke-opacity=".2"/>
 <ellipse cx="180" cy="222" rx="90" ry="12.5" stroke="#f1ffff" stroke-opacity=".8"/>
 <g class="float">
  <use href="#outline" transform="translate(-18 1) rotate(-13 180 116)" stroke="#9dede1" stroke-width="2" fill="url(#back)"/>
  <use href="#outline" transform="translate(25 -1) rotate(13 180 116)" stroke="#c9e8ff" stroke-width="2.4" fill="url(#back)"/>
  <use href="#outline" transform="translate(2 5)" fill="#006760" opacity=".67"/>
  <use href="#outline" fill="url(#rim)" stroke="url(#edge)" stroke-width="2"/>
  <use href="#outline" transform="translate(180 116) scale(.91) translate(-180 -116)" fill="url(#face)" stroke="url(#edge)" stroke-width="1.5"/>
  <path d="M180 41Q183 41 187 43L237 61Q243 63 243 71V113C243 150 217 178 180 194Z" fill="url(#fold)"/>
  <path d="M180 41V194" stroke="#a8fff4" opacity=".2"/>
  <path d="M118 124Q167 84 242 78V67Q242 64 236 61L186 43Q180 40 174 43L124 61Q117 64 117 70V112Z" fill="url(#sheen)"/>
  <g class="check-art" stroke-linecap="round" stroke-linejoin="round">
   <use href="#tick" transform="translate(.5 4)" stroke="#015c57" stroke-opacity=".45" stroke-width="15"/>
   <use href="#tick" transform="translate(.5 2)" stroke="#a7ede1" stroke-width="14"/>
   <use href="#tick" stroke="white" stroke-width="14"/>
  </g>
 </g>
 <use href="#glint" transform="translate(273 47) scale(1.25)" fill="#72cacf"/>
 <use href="#glint" transform="translate(77 146) scale(.87)" fill="#5ecbb8"/>
 <use href="#glint" transform="translate(288 157) scale(.57)" fill="#9ebde0"/>
 <circle cx="84" cy="68" r="3" fill="#6dd6be"/><circle cx="269" cy="187" r="2.4" fill="#2faca3" opacity=".6"/>
</svg>`;

const cloud=`<svg class="cloud-art" viewBox="0 0 180 142" fill="none" aria-hidden="true">
 <defs>
  <linearGradient id="vapour" x1=".3" x2=".7" y2="1">
    <stop stop-color="white"/><stop offset=".48" stop-color="#d7fff6"/><stop offset="1" stop-color="#6be2d2"/>
  </linearGradient>
  <linearGradient id="depth" x2=".36" y2="1">
    <stop stop-color="#8de8d7"/><stop offset="1" stop-color="#099c92"/>
  </linearGradient>
  <path id="fluff" d="M48 106a25 25 0 0 1-2-50 39 39 0 0 1 75-1 26 26 0 0 1 2 51Z"/>
 </defs>
 <g transform="rotate(-9 90 75)">
  <use href="#fluff" fill="url(#depth)" transform="translate(5 7)"/>
  <use href="#fluff" stroke="#fff" stroke-width="1.5" fill="url(#vapour)"/>
  <g class="synced" transform="translate(120 95)">
    <circle cy="3" r="28" fill="#08665d"/><circle r="28" fill="url(#depth)" stroke="#d2fff0" stroke-width="2"/>
    <path d="m-11 0 8 8 15-16" stroke="white" stroke-width="5.5" stroke-linecap="round" stroke-linejoin="round"/>
  </g>
 </g><path d="M143 14q1 9 10 10-9 1-10 10-1-9-10-10 9-1 10-10" fill="#cefff8"/>
</svg>`;


export const markup = `<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
  <meta name="color-scheme" content="light dark">
  <meta name="theme-color" media="(prefers-color-scheme:light)" content="#f6fbfc">
  <meta name="theme-color" media="(prefers-color-scheme:dark)" content="#0a171c">
  <title>Stealth 账号中心</title>
  <link rel="icon" type="image/svg+xml" href="/account/brand.svg">
  <link rel="stylesheet" href="/account/app.css">
  <script src="/account/app.js" defer></script>
</head>
<body class="loading">
${sprite}
<header class="top">
  <div class="brand">${mark}Stealth</div>
  <button class="status" id="status" type="button" aria-haspopup="dialog"><span class="dot"></span><span id="statusText">正在连接</span></button>
</header>
<main>
  <div id="connecting" role="status">正在连接账号服务…</div>
  <section id="welcome" class="welcome" aria-labelledby="heading">
    <div class="art">${waveLayer()}${shield}</div>
    <div class="panel">
      <h1 id="heading" tabindex="-1">登录 Stealth</h1>
      <p id="intro" class="intro">查看云端同步状态，管理已登录的设备</p>
      <form id="emailForm" novalidate>
        <label for="email">邮箱地址</label>
        <div class="field">${icon("mail")}<input id="email" type="email" inputmode="email" autocomplete="email" autocapitalize="none" autocorrect="off" spellcheck="false" maxlength="254" placeholder="输入邮箱地址" required dir="ltr" aria-describedby="message"></div>
        <button id="send" class="primary" type="submit" disabled><span>获取验证码</span>${icon("arrow")}</button>
      </form>
      <form id="codeForm" hidden novalidate>
        <div class="row"><label for="code">6 位验证码</label><button type="button" id="change" class="link">更换邮箱</button></div>
        <div class="digits" id="digits">
          <input id="code" type="text" inputmode="numeric" enterkeyhint="go" autocomplete="one-time-code" pattern="[0-9]{6}" maxlength="16" aria-describedby="message" required>
          <span></span><span></span><span></span><span></span><span></span><span></span>
        </div>
        <button type="submit" id="verify" class="primary"><span>登录</span>${icon("arrow")}</button>
        <button type="button" id="resend" class="link" disabled>重新发送</button>
      </form>
      <p id="message" class="message" role="alert" hidden></p>
      <p id="limit" hidden>${icon("info")}<span id="note"></span></p>
      <noscript>请启用 JavaScript 后刷新页面以登录。</noscript>
      <button type="button" class="link" id="retry" hidden>重新连接</button>
    </div>
  </section>
  <section id="account" hidden aria-labelledby="identity">
    <div class="profile">
      <div class="avatar" aria-hidden="true">${icon("person")}</div>
      <div class="identity"><h1 id="identity" tabindex="-1">账号中心</h1><p id="mail"></p></div>
      <button type="button" id="logout" class="quiet">${icon("logOut")}退出登录</button>
    </div>
    <div class="overview">
      <section class="summary">
        <div class="sync-top"><h2>云端同步</h2><button id="refresh" class="circle" type="button" aria-label="刷新账号信息">${icon("refresh")}</button></div>
        ${cloud}
        <p id="syncTitle"></p>
        <p id="syncInfo"></p>
        <button type="button" id="detail" aria-haspopup="dialog"><span>同步详情</span>${icon("next")}</button>
      </section>
      <section class="card devices">
        <div class="section-head"><h2>登录设备</h2><span id="count"></span></div>
        <div id="devices"></div>
        <button id="others" class="link" type="button">退出其他设备</button>
      </section>
      <section class="card activity">
        <div class="section-head"><h2>最近活动</h2><button id="more" class="link" type="button">查看更多${icon("next")}</button></div>
        <div id="events"></div>
      </section>
    </div>
  </section>
</main>
<footer><button id="privacy" type="button" aria-haspopup="dialog">${icon("lock")}关于账号与保险箱${icon("next")}</button></footer>
<dialog id="dialog" aria-labelledby="title">
  <div class="dialog-head"><h2 id="title"></h2><button id="close" type="button" class="circle" aria-label="关闭">${icon("close")}</button></div>
  <div id="content"></div>
  <p class="message" id="dialogMessage" role="alert" hidden></p>
  <div id="actions"></div>
</dialog>
<div id="toast" role="status" hidden></div>
</body>
</html>`;
