// One challenge per email delivery. No email, OTP, vault data or bearer token is sent to Turnstile.
const provider = "https://challenges.cloudflare.com";
const action = web => web==="admin" ? "stealth_admin" : web ? "stealth_web" : "stealth_desktop";
const siteKeyPattern = /^[A-Za-z0-9_-]{12,128}$/;

export function mailPolicy(env) {
  const native = typeof env.EMAIL?.send === "function";
  const resend = !native && !!env.RESEND_API_KEY;
  const test = resend && /@resend\.dev\s*>?\s*$/i.test(env.MAIL_FROM || "");
  // A provider change must not disable verification. Only Resend's own
  // restricted test sender may run without a widget while onboarding.
  const required = !!(env.TURNSTILE_SITE_KEY || env.TURNSTILE_SECRET_KEY || native || (resend && !test));
  // Count provider attempts, even if an upstream response is lost. A bad limit must fail closed.
  const daily = Number(env.AUTH_EMAIL_DAILY_LIMIT ?? (resend ? 90 : 1000));
  const ready = !!(env.MAIL_FROM && (native || resend) && env.TOKEN_SECRET) &&
    Number.isSafeInteger(daily) && daily >= 1 && daily <= 1000000 &&
    (!required || (siteKeyPattern.test(env.TURNSTILE_SITE_KEY || "") && !!env.TURNSTILE_SECRET_KEY?.trim()));
  return { required, ready, test, daily };
}

export async function verifyHuman(request, env, token, web, readJson) {
  if (typeof token !== "string" || !token.length || token.length > 2048 || /\s/.test(token)) return false;
  const response = await fetch(provider + "/turnstile/v0/siteverify", {
    method: "POST", redirect: "error", signal: AbortSignal.timeout(8000),
    body: new URLSearchParams({secret:env.TURNSTILE_SECRET_KEY, response:token})
  });
  if (!response.ok) {
    await response.body?.cancel();
    throw new Error("Verification unavailable");
  }
  const result = await readJson(response, 16384);
  if (!result || typeof result.success !== "boolean" ||
      result["error-codes"]?.some(code => ["invalid-input-secret","missing-input-secret","internal-error"].includes(code)))
    throw new Error("Verification unavailable");
  return result.success === true && result.hostname === new URL(request.url).hostname &&
    result.action === action(web);
}

export const verificationFrame=String.raw`  // The provider runs in a temporary frame. The form, email and code never enter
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
      cancel.disabled = false;
      cancel.onclick = stop;
      frame.onerror = () => end(null,error());
      panel.hidden = false;
      frame.classList.toggle("compact",host.clientWidth < 322);
      host.replaceChildren(frame);
      panel.scrollIntoView({block:"nearest"});
    });
  }`;

// This short-lived page is also used in the desktop's isolated WebView. Only this page
// can load the challenge provider. Never insert provider script into the account dashboard.
const checkScript = String.raw`"use strict";
(() => {
  const node = document.getElementById("check");
  let done = false;
  function finish(value) {
    if (done) return;
    done = true;
    if (node.dataset.client === "web") {
      if (window.parent !== window) window.parent.postMessage({stealthCheck:value}, location.origin);
    } else if (window.top === window) window.chrome?.webview?.postMessage(value);
  }
  const fail = () => { finish(""); return true; };
  try {
    if (!window.turnstile) return fail();
    window.turnstile.render(node, {
      sitekey:node.dataset.site, action:node.dataset.action, theme:"auto", language:"zh-cn",
      size:document.documentElement.clientWidth < 322 ? "compact" : "flexible",
      callback:finish, "error-callback":fail, "expired-callback":fail, "timeout-callback":fail
    });
  } catch { fail(); }
})();
`;

export function checkPage(path, env, head, admin=false) {
  // Admin verification must remain independent of email delivery.
  const {ready,required} = admin
    ? {ready:siteKeyPattern.test(env.TURNSTILE_SITE_KEY || "") && !!env.TURNSTILE_SECRET_KEY?.trim(),required:true}
    : mailPolicy(env);
  if (!ready || !required) return new Response(null, {status:404,headers:{"cache-control":"no-store"}});
  const web = path === "/account/check/web";
  const script = path === "/account/check.js";
  const policy = "default-src 'none'; script-src 'self' " + provider + "; frame-src " + provider +
    "; style-src 'self'; connect-src 'self' " + provider + "; base-uri 'none'; form-action 'none'; frame-ancestors " +
    (web ? "'self'" : "'none'");
  const body = script ? checkScript : '<!doctype html><html lang="zh-CN"><head><meta charset="utf-8">' +
    '<meta name="viewport" content="width=device-width, initial-scale=1"><meta name="color-scheme" content="light dark">' +
    '<title>Stealth 安全验证</title><link rel="stylesheet" href="/account/check.css">' +
    '<script defer src="' + provider + '/turnstile/v0/api.js?render=explicit"></script>' +
    '<script defer src="/account/check.js"></script></head><body><div id="check" data-site="' + env.TURNSTILE_SITE_KEY +
    '" data-client="' + (web ? 'web' : 'desktop') + '" data-action="' + action(admin?"admin":web) + '"></div></body></html>';
  const style = path === "/account/check.css";
  return new Response(head ? null : style ? "body{margin:0;display:grid;justify-items:center}#check{width:100%;text-align:center}" : body, {
    headers:{
      "content-type":(script ? "text/javascript" : style ? "text/css" : "text/html") + "; charset=utf-8",
      "content-security-policy":policy, "cache-control":"private, no-store, no-transform",
      "referrer-policy":"no-referrer","x-content-type-options":"nosniff","x-robots-tag":"noindex, nofollow",
      "permissions-policy":"camera=(), microphone=(), geolocation=(), payment=()",
      "x-frame-options":web ? "SAMEORIGIN" : "DENY", "cross-origin-resource-policy":"same-origin"
    }
  });
}
