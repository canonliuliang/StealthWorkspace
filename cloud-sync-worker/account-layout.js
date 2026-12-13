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
export const sprite = '<svg class="sprite" aria-hidden="true" width="0" height="0">' +
  Object.entries(icons).map(([name,shapes])=>'<symbol id="i-'+name+'" viewBox="0 0 24 24">'+shapes+'</symbol>').join("") + '</svg>';
export function icon(name) {
  return '<svg class="icon" aria-hidden="true"><use href="#i-'+name+'"></use></svg>';
}

// The aperture and plate geometry match Assets/AppIcon.svg and WorkspaceBrandTemplate.
const aperture = '<path d="M320 224H704Q752 224 752 272V368H416V480H272V272Q272 224 320 224Z M704 800H320Q272 800 272 752V656H608V544H752V752Q752 800 704 800Z"/>';
export const mark = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1024 1024" aria-hidden="true">
  <rect class="plate" x="64" y="64" width="896" height="896" rx="208" fill="#152622"/>
  <g class="aperture" fill="#91E5CD">${aperture}</g>
</svg>`;

// The two families of curves share a horizon with the floating mark.
function waveLayer() {
  let paths="";
  for(let i=0;i<18;i++) {
    paths+='<path d="M-15 '+(108+i*4.7)+' C155 '+(38+i*8)+' 245 '+(337-i*4)+' 425 '+(210+i*1.7)+' S660 '+(40+i*10)+' 815 '+(130+i*5.6)+'"/>';
  }
  return '<svg class="waves" aria-hidden="true" viewBox="0 0 800 350" fill="none" preserveAspectRatio="none"><defs><linearGradient id="wave"><stop stop-color="#44c9b5" stop-opacity=".1"/><stop offset=".21" stop-color="#51bdae"/><stop offset=".53" stop-color="#5fccce" stop-opacity=".2"/><stop offset=".79" stop-color="#68a3e1"/><stop offset="1" stop-color="#91b5ff" stop-opacity=".1"/></linearGradient></defs><g stroke="url(#wave)" stroke-width=".85">'+paths+'</g></svg>';
}

// Frosted glass layers behind the same two strokes as the app icon.
const artwork = `<svg class="brand-art" viewBox="0 0 360 258" fill="none" aria-hidden="true">
 <defs>
  <linearGradient id="edge" x1=".14" y1=".07" x2=".9" y2="1">
    <stop stop-color="#fff"/><stop offset=".26" stop-color="#d5fff6"/><stop offset=".58" stop-color="#76cabb"/><stop offset="1" stop-color="#0a4d49"/>
  </linearGradient>
  <linearGradient id="graphite" x1=".14" y1="0" x2=".82" y2=".96">
    <stop stop-color="#47756a"/><stop offset=".28" stop-color="#214c43"/><stop offset=".68" stop-color="#132e2a"/><stop offset="1" stop-color="#102724"/>
  </linearGradient>
  <linearGradient id="jade" x1=".1" y1="0" x2=".7" y2="1">
    <stop stop-color="#ebfff9"/><stop offset=".32" stop-color="#a3f6d9"/><stop offset=".77" stop-color="#80e6c6"/><stop offset="1" stop-color="#63cdb5"/>
  </linearGradient>
  <linearGradient id="glass" x1=".1" x2=".91" y2="1">
    <stop stop-color="#fff" stop-opacity=".65"/><stop offset=".36" stop-color="#a5f2de" stop-opacity=".68"/><stop offset="1" stop-color="#4fc9ba" stop-opacity=".36"/>
  </linearGradient>
  <linearGradient id="ice" x1="1" y1="0" x2=".13" y2="1">
    <stop stop-color="#f2faff" stop-opacity=".84"/><stop offset=".25" stop-color="#b1d4fc" stop-opacity=".62"/><stop offset=".8" stop-color="#64c3dc" stop-opacity=".55"/><stop offset="1" stop-color="#cff9ff" stop-opacity=".31"/>
  </linearGradient>
  <linearGradient id="gloss" x2=".35" y2="1">
    <stop stop-color="#e6fff7" stop-opacity=".56"/><stop offset=".61" stop-color="#d8fff5" stop-opacity=".08"/><stop offset="1" stop-color="#cefff1" stop-opacity=".02"/>
  </linearGradient>
  <radialGradient id="foot"><stop stop-color="#097e73" stop-opacity=".32"/><stop offset="1" stop-color="#0d8b7f" stop-opacity="0"/></radialGradient>
  <rect id="tile" x="105" y="39" width="150" height="150" rx="35"/>
  <g id="cut" transform="translate(94.286 28.286) scale(.16741)">${aperture}</g>
  <path id="glint" d="M0-10Q1-1 9 0Q1 1 0 10Q-1 1-9 0Q-1-1 0-10"/>
 </defs>
 <ellipse cx="180" cy="222" rx="96" ry="15" fill="url(#foot)"/>
 <g transform="translate(-24 1) rotate(-18 180 114)">
   <use href="#tile" fill="url(#glass)" stroke="#67d1bc" stroke-opacity=".63" stroke-width="2.6"/>
   <use href="#tile" stroke="#e4fff6" stroke-width="1.6" transform="translate(1 -1.5)"/>
 </g>
 <g transform="translate(28 -2) rotate(16 180 114)">
   <use href="#tile" fill="url(#ice)" stroke="#9cc7ed" stroke-width="2.8" stroke-opacity=".75"/>
   <use href="#tile" stroke="#f6ffff" stroke-width="1.6" transform="translate(-1 -2)"/>
 </g>
 <g transform="rotate(-6 180 114)">
   <use href="#tile" fill="#16584b" transform="translate(2 9)" opacity=".27"/>
   <use href="#tile" fill="#0b403c" transform="translate(1.8 6)"/>
   <use href="#tile" fill="#20645a" transform="translate(1 3.6)"/>
   <use href="#tile" fill="url(#graphite)" stroke="url(#edge)" stroke-width="2.2"/>
   <path d="M107 134V74Q107 41 141 41H219Q253 41 253 74V82C197 86 136 105 107 134Z" fill="url(#gloss)"/>
   <use href="#cut" fill="#091e1a" opacity=".46" transform="translate(0 4.5)"/>
   <use href="#cut" fill="#389682" transform="translate(0 2.5)"/>
   <use href="#cut" fill="url(#jade)" stroke="#cbfff1" stroke-width="4"/>
 </g>
 <use href="#glint" transform="translate(282 47) scale(1.15)" fill="#5bc8bf"/>
 <use href="#glint" transform="translate(57 133) scale(.87)" fill="#48bc9f"/>
 <use href="#glint" transform="translate(302 148) scale(.56)" fill="#8abbdc"/>
 <circle cx="77" cy="61" r="3" fill="#6bd4b9"/><circle cx="271" cy="192" r="2.4" fill="#2faca3" opacity=".63"/>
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
    <div class="art">${waveLayer()}${artwork}</div>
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
      <div id="checkPanel" hidden>
        <p role="status">请完成安全验证</p>
        <div id="checkFrame"></div>
        <button id="cancelCheck" class="link" type="button">取消验证</button>
      </div>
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
      <a id="manage" href="/admin" hidden>${icon("shield")}管理后台</a>
      <button type="button" id="logout" class="quiet">${icon("logOut")}退出登录</button>
    </div>
    <div class="overview">
      <section class="summary">
        <div class="sync-top"><h2>云端同步</h2><button id="refresh" class="circle" type="button" aria-label="刷新账号信息">${icon("refresh")}</button></div>
        ${cloud}
        <p id="syncTitle"></p>
        <p id="syncInfo"></p>
        <div id="capacity" hidden>
          <p><span>云空间</span><span id="spaceValue"></span></p>
          <progress id="spaceBar" aria-label="已用云空间" max="1" value="0"></progress>
        </div>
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
