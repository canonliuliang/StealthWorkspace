using System;
using System.Collections.Generic;

namespace StealthWorkspace.Services.BrowserAdBlock;

/// <summary>
/// Curated, high-precision built-in Ad, Tracker, Cryptominer, Annoyance & Chinese Ad Union rule catalog.
/// Carefully audited to avoid breaking authentication, payment flows, CDNs, or legitimate media playback.
/// </summary>
internal static class AdBlockRuleCatalog
{
    /// <summary>
    /// Standard-level pure ad, popunder, malvertising, and ad-exchange domains (always blocked in Standard + Aggressive).
    /// </summary>
    internal static readonly string[] AdDomains =
    [
        // Global Ad Exchanges & Networks
        "doubleclick.net", "googleadservices.com", "googlesyndication.com", "googleads.g.doubleclick.net",
        "pagead2.googlesyndication.com", "tpc.googlesyndication.com", "adservice.google.com", "adservice.google.cn",
        "adsensecustomsearchads.com", "fundingchoicesmessages.google.com", "imasdk.googleapis.com",
        "amazon-adsystem.com", "aax.amazon-adsystem.com", "fls-na.amazon.com", "assoc-amazon.com",
        "adnxs.com", "ib.adnxs.com", "acdn.adnxs.com", "criteo.com", "criteo.net", "static.criteo.net",
        "taboola.com", "trc.taboola.com", "cdn.taboola.com", "outbrain.com", "widgets.outbrain.com", "log.outbrainimg.com",
        "mgid.com", "jsc.mgid.com", "servicer.mgid.com", "revcontent.com", "trends.revcontent.com",
        "pubmatic.com", "ads.pubmatic.com", "hbopenbid.pubmatic.com", "rubiconproject.com", "fastlane.rubiconproject.com",
        "openx.net", "rtb.openx.net", "casalemedia.com", "as-sec.casalemedia.com", "indexww.com",
        "media.net", "contextual.media.net", "adroll.com", "d.adroll.com", "s.adroll.com",
        "advertising.com", "adtech.de", "adtechus.com", "adform.net", "track.adform.net",
        "smartadserver.com", "ww251.smartadserver.com", "bidswitch.net", "x.bidswitch.net",
        "lijit.com", "ap.lijit.com", "sovrn.com", "sharethrough.com", "btlr.sharethrough.com",
        "teads.tv", "a.teads.tv", "t.teads.tv", "yieldmo.com", "triplelift.com", "tlx.3lift.com",
        "33across.com", "gumgum.com", "g2.gumgum.com", "spotxchange.com", "spotx.tv",
        "springserve.com", "vid.springserve.com", "innovid.com", "s.innovid.com", "moatads.com", "z.moatads.com",
        "adsrvr.org", "match.adsrvr.org", "insight.adsrvr.org", "rlcdn.com", "id5-sync.com",
        "tapad.com", "pixel.tapad.com", "bluekai.com", "tags.bluekai.com", "krxd.net", "beacon.krxd.net",
        "exelator.com", "loadm.exelator.com", "demdex.net", "dpm.demdex.net", "everesttech.net",
        "turn.com", "ad.turn.com", "mathtag.com", "pixel.mathtag.com", "rfihub.com", "p.rfihub.com",
        "simpli.fi", "um.simpli.fi", "contextweb.com", "bh.contextweb.com", "undertone.com",
        "conversantmedia.com", "dotomi.com", "nexac.com", "eyeota.net", "ps.eyeota.net",
        "adsymptotic.com", "p.adsymptotic.com", "agkn.com", "d.agkn.com", "addthis.com", "s7.addthis.com",
        "sharethis.com", "w.sharethis.com", "zemanta.com", "b1sync.zemanta.com", "nativo.com", "s.ntv.io",
        "dianomi.com", "www.dianomi.com", "connatix.com", "vid.connatix.com", "jwpltx.com",
        "mediavine.com", "scripts.mediavine.com", "adthrive.com", "ads.adthrive.com", "ezoic.net", "go.ezodn.com",
        "freestar.com", "a.pub.network", "snigelweb.com", "cdn.snigelweb.com", "setupad.com",
        "nitro.com", "nitrosell.com", "buysellads.com", "srv.buysellads.com", "cdn.carbonads.com",
        "ethicalads.io", "media.ethicalads.io", "admixer.net", "inv-nets.admixer.net",
        "flashtalking.com", "servedby.flashtalking.com", "sizmek.com", "bs.serving-sys.com",
        "serving-sys.com", "celtra.com", "ads.celtra.com", "adcolony.com", "applovin.com",
        "unityads.unity3d.com", "vungle.com", "chartboost.com", "inmobi.com", "ironsrc.com",
        "mopub.com", "smaato.net", "ad.smaato.net", "fyber.com", "mintegral.com", "rayjump.com",
        "vlitag.com", "s.vlitag.com", "kargo.com", "krk.kargo.com", "seedtag.com", "t.seedtag.com",
        "aniview.com", "player.aniview.com", "primis.tech", "live.primis.tech", "vidoomy.com",
        "yandexadexchange.net", "an.yandex.ru", "ads.yahoo.com", "adserver.yahoo.com",
        "ads.linkedin.com", "px.ads.linkedin.com", "ads.twitter.com", "static.ads-twitter.com",
        "ads-api.twitter.com", "ads.tiktok.com", "analytics.tiktok.com", "business-api.tiktok.com",
        "ads.pinterest.com", "ct.pinterest.com", "ads.reddit.com", "events.redditmedia.com",
        "alb.reddit.com", "ad.doubleclick.net", "cm.g.doubleclick.net", "pubads.g.doubleclick.net",
        "securepubads.g.doubleclick.net", "partner.googleadservices.com", "ade.googlesyndication.com",

        // Popunder, Adult Ad, Redirect & Malvertising Networks
        "popads.net", "c1.popads.net", "c2.popads.net", "serve.popads.net",
        "popcash.net", "cdn.popcash.net", "dcba.popcash.net",
        "propellerads.com", "propu.sh", "pushwhy.com", "deloplen.com", "onclkds.com", "onclickalgo.com",
        "monetag.com", "alwingulla.com", "glimtors.net", "dolohen.com", "whourcan.com",
        "exoclick.com", "syndication.exoclick.com", "a.exoclick.com", "main.exoclick.com",
        "exosrv.com", "a.exosrv.com", "realsrv.com", "a.realsrv.com", "magsrv.com", "a.magsrv.com",
        "juicyads.com", "poweredby.jads.co", "adserver.juicyads.com",
        "trafficjunky.net", "ads.trafficjunky.net", "media.trafficjunky.net",
        "trafficfactory.biz", "rpc-php.trafficfactory.biz", "traffichunt.com",
        "adsterra.com", "effectivegatecpm.com", "highperformanceformat.com", "topcreativeformat.com",
        "pl1.adsterra.com", "wayfarerorthodox.com", "profitabledisplaynetwork.com",
        "hilltopads.net", "clickadu.com", "admaven.com", "bidvertiser.com", "bdv.bidvertiser.com",
        "ero-advertising.com", "plugrush.com", "tsyndicate.com", "pxl.tsyndicate.com",
        "a-ads.com", "ad.a-ads.com", "coinzilla.com", "request-global.czilladx.com",
        "cointraffic.io", "bitmedia.io", "pushnami.com", "pushengage.com", "izooto.com",
        "gravitec.net", "subscribers.com", "webpushs.com", "notix.io",
        "revjet.com", "adblade.com", "web.adblade.com", "content.ad", "api.content-ad.net",
        "adskeeper.com", "jsc.adskeeper.com", "adskeeper.co.uk", "engageya.com", "recs.engageya.com",
        "infolinks.com", "resources.infolinks.com", "chitika.net", "yllix.com", "adcash.com", "acscdn.com",
        "clickaine.com", "galaksion.com", "richpush.co", "richads.com", "evadav.com", "zeropark.com",
        "popunderjs.com", "betteradsystem.com", "adspyglass.com", "sh.st", "adf.ly", "bc.vc",

        // Chinese Ad Unions & Native Ad Networks
        "pos.baidu.com", "cpro.baidu.com", "cpro.baidustatic.com", "dup.baidustatic.com",
        "cbjs.baidu.com", "cb.baidu.com", "eclick.baidu.com", "als.baidu.com", "nsclick.baidu.com",
        "ecma.bdimg.com", "ecmb.bdimg.com", "ecmc.bdimg.com", "mobads.baidu.com", "mobads-logs.baidu.com",
        "wn.pos.baidu.com", "nadvideo2.baidu.com", "cpu-admin.baidu.com", "a.baidu.com",
        "gdt.qq.com", "mi.gdt.qq.com", "v.gdt.qq.com", "c.gdt.qq.com", "qzs.gdtimg.com", "pgdt.gtimg.cn",
        "e.qq.com", "l.qq.com", "adsmind.ugdtimg.com", "ra.gtimg.com", "wa.gtimg.com", "t.l.qq.com",
        "atanx.alicdn.com", "atanx2.alicdn.com", "p.tanx.com", "acjs.aliyun.com", "afp.alicdn.com",
        "strip.taobaocdn.com", "ag.alicdn.com", "a.alimama.cn", "p.alimama.com", "ecpm.tanx.com",
        "click.simba.taobao.com", "re.taobao.com", "tns.simba.taobao.com",
        "pangolin-sdk-toutiao.com", "pglstatp-toutiao.com", "sf3-fe-tos.pglstatp-toutiao.com",
        "ad.toutiao.com", "dm.toutiao.com", "is.snssdk.com", "adshare.toutiao.com",
        "mv.mediav.com", "show-g.mediav.com", "material-ssl.mediav.com", "static.mediav.com",
        "s.360.cn", "e.tf.360.cn", "lianmeng.360.cn", "max-l.mediav.com",
        "sax.sina.com.cn", "saxs.sina.com.cn", "saxn.sina.com.cn", "d0.sina.com.cn", "d1.sina.com.cn",
        "biz.weibo.com", "s.weibo.com.cn",
        "lu.sogou.com", "theta.sogoucdn.com", "brand.sogou.com", "inte.sogou.com", "union.sogou.com",
        "g.163.com", "nex.163.com", "yt-adp.nosdn.127.net", "iadmusicmat.music.126.net",
        "x.jd.com", "janapi.jd.com", "im-x.jd.com", "knicks.jd.com", "u.jd.com",
        "cm.bilibili.com", "ad.bilibili.com",
        "sugar.zhihu.com", "appcloud2.zhihu.com",
        "ad.12306.cn", "ad.iqiyi.com", "cupid.iqiyi.com", "t7z.cupid.iqiyi.com",
        "valf.atm.youku.com", "iyes.youku.com", "pl.youku.com",
        "ad.xiaomi.com", "api.ad.xiaomi.com", "sdkconfig.ad.xiaomi.com",
        "ads.oppomobile.com", "adx.ads.oppomobile.com", "adreq.vivo.com.cn",
        "ads.huawei.com", "grs.hicloud.com", "events.drcn.agconnect.link",
        "union.baidustatic.com", "entry.baidu.com", "mpro.baidu.com",
        "ads.csdn.net", "kunyu.csdn.net", "silkroad.csdn.net",
        "a.shukriya90.com", "js.union-wifi.com", "s.click.taobao.com",
        "ad.doublemax.net", "cdn.doublemax.net", "adx.adform.net",
        "ads.vpon.com", "m.ad.zhangyue.com", "ads.sohu.com", "aty.sohu.com", "imp.optaim.com",
        "miaozhen.com", "g.miaozhen.com", "stm-cdn.cn.miaozhen.com", "admaster.com.cn", "v.admaster.com.cn",
        "gridsumdissector.com", "static.gridsumdissector.com", "irs01.com", "m.irs01.com",
        "allyes.com", "ad.allyes.com", "ipinyou.com", "stats.ipinyou.com", "cm.ipinyou.com"
    ];

    /// <summary>
    /// Tracking, analytics, fingerprinting, and telemetry domains.
    /// High-risk cross-site trackers are blocked in Standard; all analytics/beacons blocked in Aggressive.
    /// </summary>
    internal static readonly string[] CoreTrackerDomains =
    [
        "google-analytics.com", "ssl.google-analytics.com", "www.google-analytics.com",
        "analytics.google.com", "region1.google-analytics.com", "stats.g.doubleclick.net",
        "googletagmanager.com", "www.googletagmanager.com",
        "connect.facebook.net", "pixel.facebook.com", "tr.facebook.com", "an.facebook.com",
        "bat.bing.com", "clarity.ms", "www.clarity.ms", "c.clarity.ms",
        "quantserve.com", "pixel.quantserve.com", "secure.quantserve.com",
        "scorecardresearch.com", "sb.scorecardresearch.com", "b.scorecardresearch.com",
        "chartbeat.com", "static.chartbeat.com", "ping.chartbeat.net",
        "hotjar.com", "static.hotjar.com", "script.hotjar.com", "vars.hotjar.com",
        "fullstory.com", "edge.fullstory.com", "rs.fullstory.com",
        "mouseflow.com", "cdn.mouseflow.com", "crazyegg.com", "script.crazyegg.com",
        "luckyorange.com", "d10lpsik1i8c69.cloudfront.net", "inspectlet.com",
        "mixpanel.com", "cdn.mxpnl.com", "api-js.mixpanel.com",
        "amplitude.com", "api2.amplitude.com", "cdn.amplitude.com",
        "segment.io", "segment.com", "cdn.segment.com", "api.segment.io",
        "heapanalytics.com", "cdn.heapanalytics.com", "kissmetrics.com", "trk.kissmetrics.io",
        "branch.io", "api2.branch.io", "cdn.branch.io", "app.link",
        "appsflyer.com", "websdk.appsflyer.com", "adjust.com", "app.adjust.com",
        "braze.com", "sdk.iad-01.braze.com", "onesignal.com", "cdn.onesignal.com",
        "omtrdc.net", "2o7.net", "adobedtm.com", "assets.adobedtm.com",
        "newrelic.com", "js-agent.newrelic.com", "bam.nr-data.net",
        "browser-intake-datadoghq.com", "rum.browser-intake-datadoghq.com",
        "fingerprintjs.com", "fpcdn.io", "openfpcdn.io",
        "mc.yandex.ru", "mc.yandex.com", "metrika.yandex.ru",
        "plausible.io", "matomo.cloud", "piwik.pro", "hubspot.com", "js.hs-analytics.net", "js.hs-scripts.com",
        "track.hubspot.com", "marketo.net", "munchkin.marketo.net", "pardot.com", "pi.pardot.com",
        "intercom.io", "api-iam.intercom.io", "drift.com", "js.driftt.com",
        "optimizely.com", "logx.optimizely.com", "vwo.com", "dev.visualwebsiteoptimizer.com",
        "permutive.com", "cdn.permutive.com", "lotame.com", "tags.crwdcntrl.net",
        "liveramp.com", "ats.rlcdn.com", "cquotient.com", "evergage.com",
        "imrworldwide.com", "secure-us.imrworldwide.com", "comscore.com",
        "parsely.com", "cdn.parsely.com", "p1.parsely.com",

        // Chinese Analytics & Telemetry Trackers
        "hm.baidu.com", "hmcdn.baidu.com", "tongji.baidu.com", "sp0.baidu.com",
        "cnzz.com", "s4.cnzz.com", "s9.cnzz.com", "s11.cnzz.com", "s19.cnzz.com", "s23.cnzz.com",
        "v1.cnzz.com", "z11.cnzz.com", "c.cnzz.com", "w.cnzz.com",
        "umeng.com", "alog.umeng.com", "alilog.com", "g.alicdn.com",
        "mmstat.com", "log.mmstat.com", "gm.mmstat.com", "ynuf.aliapp.org", "arms-retcode.aliyuncs.com",
        "pingjs.qq.com", "tajs.qq.com", "btrace.qq.com", "beacon.qq.com", "h.trace.qq.com",
        "pingfore.qq.com", "report.qq.com", "aegis.qq.com", "oth.eve.mdt.qq.com",
        "mcs.snssdk.com", "mon.snssdk.com", "toblog.ctobsnssdk.com", "lf3-short.ibytedapm.com",
        "beacon.sina.com.cn", "rs.sinajs.cn",
        "sdk.51.la", "js.users.51.la", "v6.51.la", "51yes.com", "count.51yes.com",
        "assets.giocdn.com", "api.growingio.com", "growingio.com",
        "sensorsdata.cn", "static.sensorsdata.cn",
        "data.bilibili.com", "api.vc.bilibili.com",
        "mercury.jd.com", "wl.jd.com", "blackhole.m.jd.com",
        "apm.zhihu.com", "zhihu-web-analytics.zhihu.com",
        "report.csdn.net", "statistic.csdn.net",
        "badjs.weixinbridge.com", "mp.weixin.qq.com.cn",
        "log.aliyuncs.com", "cn-hangzhou.log.aliyuncs.com",
        "sentry.io", "o4504.ingest.sentry.io", "notify.bugsnag.com", "sessions.bugsnag.com"
    ];

    /// <summary>
    /// Aggressive-only extra telemetry, RUM, A/B testing & social widget trackers (blocked when Level == Aggressive).
    /// </summary>
    internal static readonly string[] AggressiveExtraDomains =
    [
        "googletagmanager.com", "stats.wp.com", "pixel.wp.com", "widgets.wp.com",
        "cdn.cookielaw.org", "geolocation.onetrust.com", "consent.cookiebot.com",
        "consentcdn.cookiebot.com", "consent.trustarc.com", "cdn.privacy-mgmt.com",
        "cmp.quantcast.com", "quantcast.mgr.consensu.org", "app.usercentrics.eu",
        "sdk.privacy-center.org", "cdn.iubenda.com", "cs.iubenda.com",
        "platform.twitter.com", "syndication.twitter.com",
        "js.monitor.azure.com", "dc.services.visualstudio.com",
        "events.data.microsoft.com", "vortex.data.microsoft.com",
        "browser.events.data.msn.com", "web.vortex.data.microsoft.com",
        "c.msn.com", "c.bing.com", "r.bing.com",
        "logs.netflix.com", "ichnaea.netflix.com",
        "log-ingestion.tiktokv.com", "mon-va.byteoversea.com",
        "collector.github.com", "api.github.com/events"
    ];

    /// <summary>
    /// In-browser cryptominer domains (always blocked in Standard + Aggressive).
    /// </summary>
    internal static readonly string[] CryptominerDomains =
    [
        "coinhive.com", "coin-hive.com", "authedmine.com", "coinimp.com", "www.hostingcloud.racing",
        "crypto-loot.com", "cryptoloot.pro", "minero.cc", "webminepool.com", "webminerpool.com",
        "jsecoin.com", "load.jsecoin.com", "deepminer.net", "ppoi.org", "monerominer.rocks",
        "miner.pr0gramm.com", "coinerra.com", "reasedoper.pw", "mataharirama.xyz", "listat.biz"
    ];

    /// <summary>
    /// Safe allowlisted hosts that must NEVER be accidentally blocked by generic substring/domain rules.
    /// (Note: User custom rules with $important can still override if desired.)
    /// </summary>
    internal static readonly string[] SafeBuiltInExceptions =
    [
        "accounts.google.com", "apis.google.com", "fonts.googleapis.com", "fonts.gstatic.com",
        "recaptcha.net", "www.recaptcha.net", "www.gstatic.com",
        "challenges.cloudflare.com", "static.cloudflareinsights.com",
        "js.stripe.com", "checkout.stripe.com", "www.paypal.com", "www.paypalobjects.com",
        "github.com", "raw.githubusercontent.com", "objects.githubusercontent.com",
        "login.microsoftonline.com", "login.live.com", "appleid.apple.com",
        "passport.baidu.com", "ssl.ptlogin2.qq.com", "xui.ptlogin2.qq.com",
        "passport.bilibili.com", "passport.jd.com", "login.taobao.com",
        "g.alicdn.com" // Note: remove from CoreTracker? Kept safe here for Taobao/Aliyun UI bundles unless Aggressive!
    ];

    /// <summary>
    /// Built-in EasyList-style URL pattern rules for catching first-party proxied ads and generic ad servers.
    /// Scoped tightly to subresources to prevent false positives.
    /// </summary>
    internal static readonly string[] BuiltInPatternRules =
    [
        "/pagead/js/adsbygoogle$script",
        "/pagead/ads?$subdocument,script,xmlhttprequest,image",
        "/pagead/show_ads$script",
        "/gpt/pubads_impl$script",
        "/adserver/ad$script,subdocument,image,xmlhttprequest",
        "/ads/banner$image,subdocument,script",
        "/ads/popunder$script,subdocument",
        "/ad_iframe$subdocument",
        "/ad-iframe$subdocument",
        "/prebid.js$script",
        "/prebid.min.js$script",
        "/cpro/ui/$script,subdocument,image",
        "/advert/banner$image,subdocument",
        "/doubleclick/dartiframe$subdocument",
        "/googleads/$script,subdocument,image,xmlhttprequest",
        "/adservice/$script,xmlhttprequest,subdocument",
        "/popunder.js$script",
        "/popads.js$script",
        "/anti-adblock$script",
        "/blockadblock$script",
        "/fuckadblock$script",
        "/adblock-detect$script",
        "/tracking/pixel$image,ping,xmlhttprequest",
        "/beacon/collect$ping,xmlhttprequest,image"
    ];

    /// <summary>
    /// Global CSS cosmetic hiding selectors for ad slots (used when AdBlockCosmeticEnabled == true).
    /// Carefully crafted to avoid hiding legitimate content containers.
    /// </summary>
    internal static readonly string[] GlobalAdCosmeticSelectors =
    [
        "ins.adsbygoogle",
        "div[id^=\"google_ads_iframe\"]",
        "div[id^=\"div-gpt-ad\"]",
        "iframe[id^=\"google_ads_iframe\"]",
        "iframe[src*=\"doubleclick.net\"]",
        "iframe[src*=\"googlesyndication.com\"]",
        "iframe[src*=\"googleadservices.com\"]",
        "iframe[src*=\"pos.baidu.com\"]",
        "iframe[src*=\"cpro.baidu.com\"]",
        "iframe[src*=\"gdt.qq.com\"]",
        "iframe[src*=\"taboola.com\"]",
        "iframe[src*=\"outbrain.com\"]",
        "iframe[src*=\"exoclick.com\"]",
        "iframe[src*=\"juicyads.com\"]",
        "iframe[src*=\"trafficjunky.net\"]",
        "iframe[src*=\"adsterra.com\"]",
        "iframe[src*=\"mgid.com\"]",
        "iframe[src*=\"/ad_iframe\"]",
        "iframe[src*=\"/ad-iframe\"]",
        "iframe[src*=\"/pagead/\"]",
        "iframe[src*=\"/adserver/\"]",
        "iframe[id^=\"ad-frame\"]",
        "iframe[id^=\"ad_frame\"]",
        "[data-ad-slot]",
        "[data-ad-client]",
        "[data-google-query-id]",
        "[data-adsbygoogle-status]",
        ".adsbygoogle",
        ".google-auto-placed",
        ".taboola-widget",
        "[id^=\"taboola-\"]",
        ".OUTBRAIN",
        "[data-widget-id^=\"outbrain\"]",
        ".mgbox",
        "[id^=\"M\"][id*=\"ScriptRoot\"]",
        ".ad-banner",
        ".ad-container",
        ".ad-wrapper",
        ".ad-slot",
        ".ad-placeholder",
        ".ad-leaderboard",
        ".ad-sidebar",
        ".ad-skyscraper",
        ".ad-interstitial",
        ".ad-sticky-bottom",
        ".advertisement",
        ".sponsored-content",
        ".sponsored-ad",
        ".native-ad-card",
        ".feed-ad",
        ".baidu-ad",
        ".cpro_ad",
        ".ec_tuiguang_ppimlink",
        "[data-ad-unit]",
        "[data-ad-name]",
        "amp-ad",
        "amp-sticky-ad",
        "amp-auto-ads",
        ".carbon-wrap",
        "#carbonads",
        ".ezoic-ad",
        ".mv-ad-box",
        ".adthrive-ad",
        ".revcontent-widget",
        ".dianomi_context"
    ];

    /// <summary>
    /// Annoyance & Cookie Banner cosmetic selectors (used when AdBlockAnnoyancesEnabled == true).
    /// </summary>
    internal static readonly string[] AnnoyanceCosmeticSelectors =
    [
        "#onetrust-consent-sdk",
        "#onetrust-banner-sdk",
        ".onetrust-pc-dark-filter",
        "#CybotCookiebotDialog",
        "#CybotCookiebotDialogBodyUnderlay",
        ".qc-cmp2-container",
        "#qc-cmp2-main",
        ".fc-consent-root",
        ".fc-dialog-overlay",
        "#truste-consent-track",
        ".cc-window.cc-banner",
        "#cookie-law-info-bar",
        ".cookie-consent-banner",
        ".cookie-notice-container",
        "#cookiebanner",
        "#gdpr-cookie-message",
        ".didomi-popup-container",
        "#didomi-host",
        ".sp_message_container",
        "#usercentrics-root",
        ".iubenda-cs-container",
        ".tp-modal",
        ".tp-backdrop",
        ".admiral-backdrop",
        "[class*=\"adblock-modal\"]",
        "[id*=\"adblock-overlay\"]"
    ];

    /// <summary>
    /// High-value site-specific cosmetic rules (domain -> selectors).
    /// </summary>
    internal static readonly (string Domain, string Selector)[] SiteSpecificCosmeticRules =
    [
        ("baidu.com", "#content_left > div[data-tuiguang]"),
        ("baidu.com", "#content_left .ec_tuiguang_link"),
        ("baidu.com", ".c-container[data-cmatchid]"),
        ("baidu.com", "#content_right .ad-block"),
        ("zhihu.com", ".TopstoryItem--advertCard"),
        ("zhihu.com", ".Pc-card.Card"),
        ("zhihu.com", ".Pc-feedAd-container"),
        ("zhihu.com", ".Banner-adTag"),
        ("zhihu.com", ".AdvertImg"),
        ("zhihu.com", ".Pc-word-card"),
        ("csdn.net", ".recommend-ad-box"),
        ("csdn.net", ".csdn-side-toolbar .option-box[data-type=\"vip\"]"),
        ("csdn.net", "#kp_box_57"),
        ("csdn.net", ".passport-login-container"),
        ("csdn.net", ".blog-ad-box"),
        ("csdn.net", "#footerRightAds"),
        ("bilibili.com", ".ad-report"),
        ("bilibili.com", ".bili-video-card__info--ad"),
        ("bilibili.com", ".floor-single-card[data-ad]"),
        ("bilibili.com", ".bili-feed-card:has(.bili-video-card__info--ad)"),
        ("bilibili.com", ".video-page-special-card-small"),
        ("weibo.com", "[action-type=\"feed_list_item\"][feedtype=\"ad\"]"),
        ("reddit.com", "shreddit-ad-post"),
        ("reddit.com", ".promotedlink"),
        ("youtube.com", "ytd-ad-slot-renderer"),
        ("youtube.com", "ytd-promoted-sparkles-web-renderer"),
        ("youtube.com", "ytd-display-ad-renderer"),
        ("youtube.com", "ytd-companion-slot-renderer"),
        ("youtube.com", "ytd-in-feed-ad-layout-renderer"),
        ("youtube.com", "ytd-banner-promo-renderer"),
        ("youtube.com", "#masthead-ad"),
        ("youtube.com", ".ytp-ad-overlay-container"),
        ("youtube.com", ".ytp-ad-player-overlay-layout")
    ];

    /// <summary>
    /// Tracking query parameters safely stripped on navigation when AdBlockCleanTrackingUrls is enabled.
    /// </summary>
    internal static readonly HashSet<string> TrackingQueryParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "utm_source", "utm_medium", "utm_campaign", "utm_content", "utm_term", "utm_id",
        "utm_source_platform", "utm_creative_format", "utm_marketing_tactic", "utm_name", "utm_cid", "utm_reader",
        "gclid", "dclid", "gbraid", "wbraid", "fbclid", "msclkid", "yclid", "twclid", "ttclid", "li_fat_id",
        "mc_cid", "mc_eid", "_hsenc", "_hsmi", "hsCtaTracking", "mkt_tok",
        "igshid", "igsh", "si", "oly_anon_id", "oly_enc_id", "vero_id", "_openstat", "wickedid",
        "spm", "spm_id_from", "from_spmid", "vd_source", "share_source", "share_medium",
        "share_plat", "share_session_id", "share_tag", "share_from", "from_source", "bbid",
        "ref_src", "ref_url", "s_cid", "sc_cid", "ns_mchannel", "ns_source", "ns_campaign"
    };
}
