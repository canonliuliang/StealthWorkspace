// One challenge per email delivery. No email, OTP, vault data or bearer token is sent to Turnstile.
const provider = "https://challenges.cloudflare.com";
const action = web => web ? "stealth_web" : "stealth_desktop";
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

export function checkPage(path, env, head) {
  const {ready,required} = mailPolicy(env);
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
    '" data-client="' + (web ? 'web' : 'desktop') + '" data-action="' + action(web) + '"></div></body></html>';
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
