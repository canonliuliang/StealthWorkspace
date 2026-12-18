/* The page uses only system fonts, local vector art and same-origin resources. */
export const styles = String.raw`
:root {
  color-scheme:light dark;
  --bg:#F8FBFA; --ink:#152622; --muted:#48635D; --faint:#48635D;
  --surface:#fff; --glass:#fff; --stroke:#C9D7D4; --line:#E3EBE9; --soft:#F0F5F4;
  --green:#07634F; --tint:#E1F8F1; --accent:#087963; --on-accent:#fff; --error:#b7323c;
  --shadow:0 4px 18px #15262208; --paper:#D8F4F2;
  --display:"Segoe UI Variable Display", "Segoe UI", "Noto Sans SC", "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", sans-serif;
  --mono:"Cascadia Mono", Consolas, Menlo, "Microsoft YaHei UI", monospace;
  --ease:cubic-bezier(.2,.75,.25,1);
  font:14px/1.571 "Segoe UI Variable Text", "Segoe UI", "Microsoft YaHei UI", "Microsoft YaHei", "PingFang SC", "Noto Sans SC", sans-serif;
  -webkit-text-size-adjust:100%; color:var(--ink); background:var(--bg);
}
* { box-sizing:border-box }
[hidden] { display:none!important }
body,h1,h2,p,dl,dd { margin:0 }
body {
  display:flex; flex-direction:column; min-height:100vh; min-height:100svh; overflow-x:clip;
  background:linear-gradient(125deg,var(--paper),var(--bg) 58%);
  padding:max(env(safe-area-inset-top),0px) env(safe-area-inset-right) env(safe-area-inset-bottom) env(safe-area-inset-left);
}
button,input { font:inherit; color:inherit; border:0; background:transparent; margin:0; padding:0; border-radius:0; -webkit-appearance:none; appearance:none }
button { display:inline-flex; align-items:center; justify-content:center; gap:7px; cursor:pointer; -webkit-tap-highlight-color:transparent;
  transition:background-color .18s ease,opacity .18s ease,transform .18s var(--ease),box-shadow .18s ease }
button:disabled { cursor:default; opacity:.6 }
button:not(:disabled):active { transform:scale(.975) }
button:focus-visible { outline:3px solid var(--accent); outline-offset:3px }
h1:focus,input:focus { outline:none }
h1,h2 { font-family:var(--display); font-weight:600; letter-spacing:normal }
h1 { font-size:28px; line-height:1.357 }
h2 { font-size:20px; line-height:1.5 }
h1:lang(en) { letter-spacing:-.018em }
h2:lang(en) { letter-spacing:-.010em }
time,code,#count,#otp,#space { font-family:var(--mono); font-variant-numeric:tabular-nums }
.icon { flex:none; width:20px; height:20px; fill:none; stroke:currentColor; stroke-width:1.7; stroke-linecap:round; stroke-linejoin:round }
.sprite { position:absolute; pointer-events:none }
.top { display:flex; align-items:center; justify-content:space-between; width:min(100% - 44px,1120px); margin:0 auto; padding:17px 0; position:relative; z-index:1 }
.brand { display:flex; align-items:center; gap:14px }
.brand svg { display:block; width:120px; height:36px }
.top { flex-wrap:wrap; gap:12px }
.device-art { width:min(72%,300px,32svh); height:auto; max-height:86%; min-height:70px; aspect-ratio:1.58; position:relative; display:grid; place-items:center;
  border:2px solid var(--green); border-radius:14px; background:var(--surface) }
.device-art svg { position:absolute; width:auto; height:42%; inset:29% 0; margin:auto }
.device-art::after { content:""; position:absolute; left:-6%; bottom:-7%; width:112%; height:7%; background:var(--green); border-radius:2px 2px 10px 10px }
.device-art::before { content:""; position:absolute; bottom:-9%; right:-6%; height:78%; aspect-ratio:.6; background:var(--tint); border:2px solid var(--green); border-radius:10px; z-index:1 }
.status { font-size:13px; font-weight:500; color:var(--muted); background:var(--glass); border:1px solid var(--line); padding:0 13px; min-height:34px; border-radius:20px }
.dot { border-radius:50%; width:7px; height:7px; background:var(--muted); margin-right:2px }
[data-state=online] .dot { background:#00a17d; box-shadow:0 0 0 3px #05b7881a }
[data-state=offline] .dot { background:#ea8834; box-shadow:0 0 0 3px #ea883419 }
main { width:100%; margin:auto 0; overflow-x:clip }
#connecting { display:none }
@media (scripting:enabled) {
  .loading .welcome { display:none }
  .loading #connecting { display:block; color:var(--muted); font-size:14px; text-align:center; padding:20px; animation:fade .2s .35s both }
}
.welcome { width:min(100%,450px); margin:0 auto; padding:0 clamp(22px,7vw,32px) 18px }
.art { display:grid; place-items:center; position:relative; height:clamp(146px,26svh,252px); max-height:65vw; margin-bottom:8px; isolation:isolate; pointer-events:none }
.panel { text-align:center; position:relative }
.intro { color:var(--muted); font-size:15px; margin-top:10px; text-wrap:balance; overflow-wrap:anywhere }
.panel form { margin-top:32px; text-align:left }
label { display:block; font-size:14px; font-weight:600; margin-bottom:9px }
.field { display:flex; align-items:center; gap:11px; height:54px; width:100%; border:1px solid var(--stroke); border-radius:10px; padding:0 16px;
  color:var(--faint); background:var(--surface); box-shadow:0 2px 5px #2c586408,inset 0 1px 2px #2c586405;
  transition:border-color .18s,box-shadow .18s }
.field:focus-within,.digits:focus-within span.active { border-color:var(--accent); box-shadow:0 0 0 4px #16ad9d1f; color:var(--green) }
.field:has([aria-invalid=true]),.digits:has([aria-invalid=true]) span { border-color:var(--error) }
input { display:block; min-width:0; flex:1; width:100%; height:100%; font-size:16px; color:var(--ink); caret-color:var(--accent) }
input::placeholder { color:var(--faint); opacity:.83 }
.primary,.secondary { width:100%; min-height:52px; border-radius:10px; font-weight:600; padding:12px 14px }
.primary { color:var(--on-accent); background:var(--accent); gap:11px }
.primary.danger { color:white; background:#b5323f; box-shadow:none }
.secondary { background:var(--soft); color:var(--ink) }
.primary .icon { width:19px; stroke-width:2 }
.primary[aria-busy=true]::after { content:""; width:15px; height:15px; border:2px solid transparent; border-right-color:currentColor; border-top-color:currentColor; border-radius:50%; animation:spin .8s linear infinite }
.primary[aria-busy=true] .icon { display:none }
form .primary { margin-top:16px }
#checkPanel { margin-top:16px; color:var(--muted); text-align:center; font-size:14px }
#checkFrame iframe { display:block; border:0; width:100%; height:72px; margin:10px auto 0 }
#checkFrame iframe.compact { height:148px }
#checkPanel .link { margin:3px auto }
.message,#limit,noscript { display:flex; justify-content:center; align-items:center; gap:6px; font-size:13px; margin-top:15px; color:var(--error); text-wrap:pretty; overflow-wrap:anywhere }
#limit { color:var(--muted) }
#limit .icon,footer .icon { width:16px; height:16px }
footer { display:flex; justify-content:center; padding:12px 0 18px }
footer button { font-size:13px; min-height:44px; color:var(--muted); padding:0 12px; border-radius:14px }
footer .icon:last-child,.link .icon,#detail .icon { width:14px; height:14px }
.link { color:var(--green); font-size:14px; font-weight:600; min-height:40px; border-radius:10px; gap:2px }
.row { display:flex; align-items:center; justify-content:space-between; margin-top:-10px }
.row label { margin:0 }
.digits { display:grid; grid-template-columns:repeat(6,minmax(0,1fr)); gap:clamp(5px,2vw,10px); position:relative }
.digits span { display:grid; place-items:center; height:56px; color:var(--ink); font-weight:600; font-size:24px; font-variant-numeric:tabular-nums;
  background:var(--surface); border:1px solid var(--stroke); border-radius:12px }
.digits input { position:absolute; inset:0; opacity:0; cursor:text }
.digits:focus-within span.active:empty::after { content:""; width:2px; height:23px; background:var(--green) }
#resend,#retry { display:flex; margin:7px auto 0; font-variant-numeric:tabular-nums }
#resend:disabled { opacity:1; color:var(--muted); font-weight:400 }
/* Account overview */
body.signed { background:radial-gradient(ellipse 90% 520px at 13% -5%,var(--mist),transparent),var(--bg) }
.signed .top,#account { width:min(100% - 36px,980px); margin-inline:auto }
.signed main { margin:0 auto auto }
@supports (scrollbar-gutter:stable) { html:has(.signed) { scrollbar-gutter:stable } }
.profile { display:flex; align-items:center; gap:12px; margin:16px 3px 24px }
.avatar,.tile { display:grid; place-items:center; flex:none; width:42px; height:42px; background:var(--soft); color:var(--muted); border-radius:14px }
.avatar { width:48px; height:48px; border-radius:50%; background:var(--tint); color:var(--green) }
.avatar .icon { width:25px; height:25px }
.identity,.copy { min-width:0; flex:1 }
#identity { font-size:23px }
#mail,.copy small { display:block; font-size:13px; color:var(--muted); overflow:hidden; text-overflow:ellipsis; white-space:nowrap; margin-top:2px }
.quiet { color:var(--muted); font-size:14px; min-height:42px; border-radius:12px; padding:0 6px }
.quiet .icon { width:17px }
.overview { display:grid; grid-template-columns:minmax(0,1fr); align-items:start; gap:16px }
.summary,.card { position:relative; border-radius:22px; box-shadow:var(--shadow); overflow:clip }
.summary { isolation:isolate; padding:19px 21px 20px; background:#183732; color:#E4FBF5 }
.sync-top { display:flex; align-items:center; justify-content:space-between; margin:-6px -9px 12px 0 }
.sync-top h2 { font-size:15px; font-weight:600; color:#d3f9f2 }
.circle { height:40px; width:40px; border-radius:50%; flex:none }
#refresh[aria-busy=true] .icon { animation:spin 1s linear infinite }
.cloud-art { position:absolute; width:34%; max-width:155px; right:1.8%; top:52%; transform:translateY(-50%); z-index:-1; filter:drop-shadow(0 12px 12px #003f4340) }
.summary:not(.complete) .synced { display:none }
#syncTitle { font-size:clamp(21px,5vw,26px); font-weight:600; letter-spacing:-.035em; line-height:1.35 }
#syncTitle,#syncInfo { width:72%; text-wrap:pretty }
#syncInfo { font-size:13px; color:#daf6f1; margin-top:6px }
#capacity { margin-top:17px; width:min(68%,330px); font-size:13px; font-variant-numeric:tabular-nums }
#capacity p { display:flex; flex-wrap:wrap; gap:2px 12px; justify-content:space-between }
#spaceBar { display:block; margin-top:7px; width:100%; height:6px; appearance:none; border:0; border-radius:8px; overflow:hidden; background:#ffffff45; accent-color:#91E5CD }
#spaceBar::-webkit-progress-bar { background:transparent }
#spaceBar::-webkit-progress-value { background:#91E5CD }
#spaceBar::-moz-progress-bar { background:#91E5CD }
#detail { margin-top:19px; min-height:36px; padding:0 13px; border-radius:11px; background:#ffffff21; font-size:13px; font-weight:600 }
.card { background:var(--surface); border:1px solid var(--line); padding:14px 19px 8px }
.section-head { display:flex; align-items:center; gap:9px; min-height:38px }
#count,.badge { background:var(--soft); color:var(--muted); border-radius:99px; padding:1px 8px; font-size:13px; font-weight:600 }
.badge { color:var(--green); background:var(--tint); flex:none; font-size:11px; padding:3px 8px }
.device,.event { display:flex; align-items:center; text-align:left; gap:12px; width:100%; padding:15px 0 }
.device + .device,.event + .event { border-top:1px solid var(--line) }
.device > .icon { width:16px; color:var(--muted) }
.copy strong { display:block; font-size:15px; font-weight:600; white-space:nowrap; overflow:hidden; text-overflow:ellipsis }
.current,.tile.accent { color:var(--green); background:var(--tint) }
#others { border-top:1px solid var(--line); width:100%; min-height:52px; border-radius:0 }
#more { margin-left:auto; font-size:13px }
.event { padding:13px 0 }
.event .tile { width:34px; height:34px; border-radius:50% }
.event .icon { width:17px; height:17px }
time { font-size:13px; color:var(--muted); font-variant-numeric:tabular-nums }
.signed footer { padding-top:20px }
dialog { background:var(--surface); color:var(--ink); width:min(100%,460px); max-width:100%; max-height:86vh; max-height:86dvh; margin:auto auto 0; border:none;
  padding:19px max(22px,env(safe-area-inset-right)) calc(24px + env(safe-area-inset-bottom)) max(22px,env(safe-area-inset-left));
  border-radius:26px 26px 0 0; box-shadow:0 28px 88px #001c344d; overscroll-behavior:contain; overflow-wrap:anywhere }
dialog::backdrop { background:rgba(8,27,36,.38); backdrop-filter:blur(5px) }
body:has(dialog[open]) { overflow:hidden }
.dialog-head { display:flex; align-items:center; justify-content:space-between; gap:12px; margin:0 -6px 12px 0 }
.dialog-head h2 { font-size:21px }
.dialog-head .circle { background:var(--soft); color:var(--muted); height:36px; width:36px }
#content p { color:var(--muted); font-size:15px; margin:12px 0 0; line-height:1.7 }
#content h3 { font-size:16px; margin:19px 0 4px }
#content h3+p { margin:0 }
#content dl { padding:5px 14px; background:var(--soft); border-radius:10px; margin:16px 0 8px; font-size:14px }
#content dl div { display:grid; grid-template-columns:auto 1fr; gap:16px; padding:11px 0 }
#content dl div+div { border-top:1px solid var(--line) }
#content dt { color:var(--muted) }
#content dd { font-weight:500; text-align:right; unicode-bidi:plaintext }
#content code { display:block; margin-top:15px; padding:13px; border-radius:12px; background:var(--soft); color:var(--green); font-size:13px; user-select:all }
#content .field { background:var(--soft) }
#actions { display:grid; gap:10px; margin-top:22px }
#actions:empty { display:none }
#toast { position:fixed; width:max-content; max-width:calc(100% - 38px); left:50%; transform:translateX(-50%); bottom:calc(26px + env(safe-area-inset-bottom));
  background:var(--ink); color:var(--bg); padding:12px 20px; box-shadow:0 5px 30px #001c3430; font-size:14px; border-radius:16px; text-align:center; pointer-events:none }
@keyframes enter { from { opacity:0; transform:translateY(7px) } to { opacity:1; transform:none } }
@keyframes spin { to { transform:rotate(360deg) } }
@keyframes fade { from { opacity:0 } to { opacity:1 } }
dialog[open],.appear { animation:enter .22s var(--ease) }
dialog[open]::backdrop { animation:fade .18s ease-out }
#toast { animation:fade .16s ease-out }
@media (hover:hover) {
  .primary:not(:disabled):hover { filter:brightness(.94) }
  .link:not(:disabled):hover,footer button:hover,.quiet:hover,.device:hover { color:var(--green) }
  .circle:hover,#detail:hover { background:#ffffff30 }
  .dialog-head .circle:hover,.secondary:hover { background:var(--stroke) }
}
@media (min-width:530px) {
  dialog { margin:auto; border-radius:25px; padding:25px 27px 29px }
  .top { padding:25px 0; width:min(100% - 80px,1120px) }
  .signed .top,#account { width:min(100% - 80px,980px) }
  .profile { margin:26px 0 30px }
  #identity { font-size:28px }
  .avatar { width:56px; height:56px }
  .summary,.card { padding:21px 25px 13px }
  .summary { padding-bottom:25px }
}
@media (min-width:800px) {
  .welcome { display:grid; grid-template-columns:minmax(0,1fr) minmax(380px,44%); gap:4%; align-items:center; width:min(100% - 96px,1020px); padding:28px 0 }
  .art { height:260px; margin:0 }
  .panel { padding:clamp(30px,4vw,48px) clamp(30px,3.6vw,42px); border-radius:18px; border:1px solid var(--surface);
    background:var(--surface); box-shadow:var(--shadow); text-align:left }
  .intro { text-wrap:pretty }
  .panel form { margin-top:34px }
  footer { padding:24px 0 }
  .overview { grid-template-columns:repeat(2,minmax(0,1fr)); gap:22px }
  .summary { grid-column:1 / -1; padding:24px 30px; border-radius:24px }
  .sync-top { margin-bottom:7px }
  .cloud-art { right:8%; width:180px; max-width:21%; top:49% }
  #syncTitle { font-size:28px }
  #syncInfo { font-size:14px }
  .device { padding:16px 0 }
}
@media (max-height:700px) and (max-width:799px) {
  .top { padding-block:12px }
  .art { height:clamp(96px,21svh,148px); margin-bottom:12px }
  .panel form { margin-top:20px }
  .intro { margin-top:6px; font-size:14px }
  .welcome { padding-bottom:2px }
  footer { padding:6px 0 }
  .field,.digits span { height:49px }
  form .primary { margin-top:12px; min-height:48px }
}
@media (max-width:365px) {
  .welcome { padding-inline:19px }
  .intro { font-size:14px }
  .signed .top,#account { width:calc(100% - 24px) }
  .profile { gap:9px }
  .profile .avatar { width:39px; height:39px }
  .profile .quiet .icon { display:none }
  #identity { font-size:21px }
  .card { padding-inline:15px }
  .device { gap:7px }
  .summary { padding-inline:17px }
  .cloud-art { width:29%; right:1% }
}
@media (prefers-color-scheme:dark) {
  :root { --bg:#0C1715; --ink:#F0F5F4; --muted:#A7BAB6; --faint:#A7BAB6; --surface:#152622; --glass:#152622; --soft:#263D37;
    --line:#263D37; --stroke:#354E48; --green:#91E5CD; --tint:#06261F; --error:#ff9e9e; --accent:#91E5CD; --on-accent:#152622;
    --paper:#183732; --shadow:none }
  :is(.device-art,.brand) svg>g:first-child rect { fill:#91E5CD }
  :is(.device-art,.brand) svg>g:first-child path { fill:#152622 }
  .brand svg>g:last-child { fill:#E4FBF5 }
  .panel { border-color:var(--line) }
  .field { background:var(--bg) }
  .status { border-color:var(--stroke) }
  .dot { background:#90a6aa }
  [data-state=online] .dot { background:#37d5a4 }
}
@media (prefers-reduced-motion:reduce) {
  *,*::after,dialog[open],dialog[open]::backdrop,#toast,.appear,#refresh[aria-busy=true] .icon,.primary[aria-busy=true]::after { animation:none; transition:none }
}
@media (forced-colors:active) {
  button,.field,.digits span { border:1px solid ButtonText }
  .digits:focus-within span.active,.field:focus-within { outline:2px solid Highlight }
  :is(.device-art,.brand) svg>g:first-child rect { fill:CanvasText }
  :is(.device-art,.brand) svg>g:first-child path { fill:Canvas }
  .brand svg>g:last-child { fill:CanvasText }
  :is(.device-art,.brand) svg { forced-color-adjust:none }
  .primary,.secondary,.panel { border:1px solid ButtonText }
}
`;
