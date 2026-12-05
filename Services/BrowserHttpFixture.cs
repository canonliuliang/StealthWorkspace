using System.Net;
using System.Net.Sockets;
using System.Text;

namespace StealthWorkspace.Services;

internal sealed partial class BrowserHttpFixture : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _serving;
    private readonly List<Task> _requests = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _requestCounts = new();
    internal string Address { get; }
    internal string LastRequest { get; private set; } = "";
    internal string? LastPopupMethod { get; private set; }
    internal int CountRequests(string path) => _requestCounts.GetValueOrDefault(path);

    internal BrowserHttpFixture()
    {
        _listener.Start();
        Address = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
        _serving = ServeAsync();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                _requests.Add(HandleAsync(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        try
        {
                using NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string request = await reader.ReadLineAsync(_lifetime.Token) ?? "";
                string? header;
                string? cookie = null;
                long rangeStart = 0;
                while (!string.IsNullOrEmpty(header = await reader.ReadLineAsync(_lifetime.Token)))
                {
                    if (header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                        long.TryParse(header[13..].Split('-')[0], out rangeStart);
                    else if (header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) cookie = header[7..].Trim();
                }
                string path = request.Split(' ').ElementAtOrDefault(1) ?? "/";
                path = path.Split('?')[0];
                LastRequest = path;
                _requestCounts.AddOrUpdate(path, 1, (_, count) => count + 1);
                if ((path.StartsWith(ResourcePath, StringComparison.Ordinal) || path == ResourceWikiPath) &&
                    await TryServeResourceFixtureAsync(path, cookie, request.StartsWith("POST ", StringComparison.Ordinal), stream)) return;
                if (path == "/child") LastPopupMethod = request.Split(' ')[0];
                if (path == "/download-slow")
                {
                    const int chunks = 64, chunkSize = 65536;
                    long total = chunks * chunkSize;
                    rangeStart = Math.Clamp(rangeStart, 0, total - 1);
                    string rangeHeader = rangeStart > 0 ? $"Content-Range: bytes {rangeStart}-{total - 1}/{total}\r\n" : "";
                    byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(rangeStart > 0 ? "206 Partial Content" : "200 OK")}\r\nContent-Type: application/octet-stream\r\nAccept-Ranges: bytes\r\nETag: \"fixture-v1\"\r\n{rangeHeader}Content-Disposition: attachment; filename=slow-fixture.bin\r\nContent-Length: {total - rangeStart}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, _lifetime.Token);
                    byte[] chunk = Enumerable.Repeat((byte)0x5A, chunkSize).ToArray();
                    for (long offset = rangeStart; offset < total; offset += chunkSize)
                    {
                        await stream.WriteAsync(chunk.AsMemory(0, (int)Math.Min(chunkSize, total - offset)), _lifetime.Token);
                        await Task.Delay(70, _lifetime.Token);
                    }
                    return;
                }
                if (path == "/slow-resource") await Task.Delay(1500, _lifetime.Token);
                if (path == "/stalled-image") await Task.Delay(30000, _lifetime.Token);
                string status = path == "/challenge" ? "403 Forbidden" : path == "/missing" ? "404 Not Found" : path == "/redirect" ? "302 Found" : "200 OK";
                string extra = path == "/redirect" ? "Location: /page\r\n" : path == "/download" ? "Content-Disposition: attachment; filename=browser-check.txt\r\n" : "";
                if (path == "/gallery-csp") extra += "Content-Security-Policy: default-src 'self'; img-src 'self' data:; style-src 'none'; script-src 'nonce-fixture'\r\n";
                if (path == "/cached-script") extra += "Cache-Control: public, max-age=3600\r\n";
                string html = path switch
                {
                    "/device-frame" => """
                        <!doctype html><style>body{margin:0}button{width:100vw;height:100vh}</style><button>Test location</button><script>
                        const send = m => parent.postMessage(m, new URL(document.referrer).origin);
                        document.querySelector('button').onclick = () => {
                          send('requested');
                          navigator.geolocation.getCurrentPosition(()=>send('granted'),e=>send('geo-'+e.code),{timeout:4000});
                        };
                        send(document.featurePolicy.allowsFeature('geolocation') ? 'ready' : 'policy-denied');
                        </script>
                        """,
                    "/browser-check" or "/browser-check-work" => "<!doctype html><title>StealthWorkspace Browser Check</title><h1>Browser ready</h1>" +
                        (path == "/browser-check-work" ? "<input id='check'><script>setInterval(()=>{const start=performance.now();while(performance.now()-start<5){}},25)</script>" : ""),
                    "/cache-page" => "<!doctype html><title>Cache fixture</title><script src='/cached-script'></script><h1>Cache reload fixture</h1>",
                    "/partition-host" => $"<!doctype html><title>Partition fixture</title><script>onmessage = e => {{if (e.origin === '{Address}') window.embeddedValue = e.data;}}</script><iframe id='child'></iframe><script>child.src = '{Address}/partition-child' + location.search;</script>",
                    "/partition-child" => "<!doctype html><script>if (location.search === '?seed') localStorage.setItem('r161-partition','embedded'); parent.postMessage(localStorage.getItem('r161-partition'), new URL(document.referrer).origin);</script>",
                    "/cached-script" => "window.fixtureVersion=" + CountRequests(path) + ";",
                    "/pending-page" => "<!doctype html><title>Pending resource fixture</title><input id=check value='unsaved value'><img src=/stalled-image><script>window.ticks=0;setInterval(()=>window.ticks++,20)</script>",
                    "/gallery-lazy" => "<!doctype html><meta charset=utf-8><title>Lazy image fixture</title><img src=/image-placeholder data-src=/image-lazy-one alt='延迟长图一' width=200 height=800><img src=/image-placeholder data-original=/image-lazy-two alt='延迟长图二' width=200 height=800>",
                    "/image-placeholder" => "<svg xmlns='http://www.w3.org/2000/svg' width='1' height='1'></svg>",
                    "/gallery" or "/gallery-csp" => "<!doctype html><meta charset=utf-8><title>Image reader fixture</title><h1>图片阅读测试</h1><input id=draft value='未提交的输入'><p>使用图片右键菜单打开阅读器</p><img src=/image-wide alt='横向图片' width=360 height=240><img src=/image-tall alt='长图阅读' width=200 height=800><img src=/image-wide alt='重复图片' width=120 height=80><img src=/image-broken alt='加载失败的图片' width=200 height=200>",
                    "/image-wide" => "<svg xmlns='http://www.w3.org/2000/svg' width='1200' height='800'><rect width='1200' height='800' fill='#1c5c94'/><circle cx='600' cy='400' r='250' fill='#83c5ff'/><text x='600' y='430' font-family='sans-serif' font-size='96' text-anchor='middle'>1</text></svg>",
                    "/image-tall" or "/image-lazy-one" or "/image-lazy-two" => "<svg xmlns='http://www.w3.org/2000/svg' width='800' height='3200'><rect width='800' height='3200' fill='#2d6b50'/>" + string.Concat(Enumerable.Range(0, 8).Select(i => $"<text x='400' y='{200 + 400 * i}' fill='white' font-family='sans-serif' font-size='96' text-anchor='middle'>{i + 1}</text>")) + "</svg>",
                    "/image-broken" => "intentionally not an image",
                    "/fullscreen" => "<!doctype html><title>Fullscreen fixture</title><button id=fullscreen onclick='document.documentElement.requestFullscreen().catch(e=>window.fullscreenError=e.name+e.message)'>Enter fullscreen</button><input id=draft value='keep my draft'>",
                    _ when path.StartsWith("/episodes/", StringComparison.Ordinal) && int.TryParse(path.AsSpan(10), out int episode) =>
                        $"<!doctype html><meta charset=utf-8><title>城市漫步 · 第 {episode:D2} 集</title><style>body{{margin:8%;font:16px system-ui;color:#253431}}h1{{font-size:clamp(20px,4vw,36px)}}</style><p>本地收藏夹测试</p><h1>城市漫步 · 第 {episode:D2} 集</h1>",
                    "/reading" => "<!doctype html><meta charset=utf-8><title>Reading fixture</title><link rel=icon href=/tile><style>body{font:16px system-ui;background:#f3f4f6}main{display:grid;grid-template-columns:repeat(4,1fr);gap:16px}article{background:white;padding:12px}img{width:128px;height:128px}</style><h1>Image reading workload</h1><main>" +
                        string.Concat(Enumerable.Range(0, 48).Select(i => $"<article><img src='/tile?{i}'><p>Chapter {i}: synthetic reading content</p></article>")) + "</main>",
                    "/popup-frame" => $"<!doctype html><title>Embedded popup fixture</title><iframe src='{Address.Replace("127.0.0.1", "localhost")}/popup'></iframe>",
                    "/popup" => """
                        <!doctype html><title>Popup fixture</title><h1>Popup and reading workflow</h1>
                        <button id="open" onclick="window.child=window.open('/child','fixture-child')">Open child</button>
                        <button id="blank" onclick="window.child=window.open('about:blank');child.document.write('<title>Written child</title><h1 id=written>Written content</h1>')">Write child</button>
                        <form action="/child" method="post" target="_blank"><input name="value" value="fixture"><button id="post">Submit to new tab</button></form>
                        <a id="background" href="/child" target="_blank">Open background</a>
                        <script>sessionStorage.setItem('popup-context','kept');window.received=0;addEventListener('message',e=>{if(e.origin===location.origin&&e.data==='child-ready')window.received++});if(!new URLSearchParams(location.search).has('manual-only'))setTimeout(()=>window.open('/child','automatic'),300);</script>
                        """,
                    "/child" => "<!doctype html><title>Child fixture</title><h1>Child</h1><input id=check><script>if(window.opener)window.opener.postMessage('child-ready',location.origin);</script>",
                    "/article-ad-heavy" => """
                        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>深度技术解析：零知识加密浏览架构 - 测试科技</title>
                        <meta name="author" content="Stealth 研究组"><meta property="article:published_time" content="2026-12-05T10:00:00Z">
                        <style>
                        body { font: 16px/1.75 "Microsoft YaHei UI", sans-serif; background: #ffffff; color: #1c2422; margin: 0; overflow: hidden; }
                        .page-wrap { max-width: 960px; margin: 0 auto; padding: 24px; display: grid; grid-template-columns: 1fr 240px; gap: 24px; }
                        .ad-banner { background: #ffe4e6; border: 2px solid #e11d48; padding: 18px; margin-bottom: 16px; color: #9f1239; font-weight: bold; }
                        .sidebar { background: #f3f4f6; padding: 16px; }
                        #onetrust-banner-sdk { position: fixed; left: 0; right: 0; bottom: 0; background: #111827; color: #fff; padding: 20px; z-index: 9999; }
                        </style>
                        <script src="/pagead/js/adsbygoogle.js"></script>
                        </head><body>
                        <div class="ad-banner" id="top-ad-banner">顶部横幅广告占位（应被拦截隐藏）</div>
                        <ins class="adsbygoogle" style="display:block;height:90px;background:#fef08a;">Google AdSense Slot</ins>
                        <div id="div-gpt-ad-1" style="height:80px;background:#fed7aa;">GPT Ad Slot</div>
                        <iframe id="ad-frame-1" src="/ad_iframe" style="width:100%;height:90px;border:1px solid red;"></iframe>
                        <img id="ad-img-1" src="/ads/banner.png" width="300" height="60" alt="ad">
                        <div class="page-wrap">
                          <article class="article-content">
                            <h1>深度技术解析：零知识加密浏览架构</h1>
                            <p>在现代桌面隐私工作台中，浏览器内核不仅需要隔离本地磁盘痕迹，还必须应对无处不在的第三方广告网络、跨站追踪像素与刺眼的夜间白底网页。为了在零外部扩展依赖的前提下提供桌面级体验，我们设计了多引擎协同防护架构。</p>
                            <h2>一、五层协同广告拦截管线</h2>
                            <p>传统拦截器往往仅维护少量域名黑名单，面对动态信息流推广、反屏蔽脚本与伪装成第一方资源的广告占位显得力不从心。本引擎在网络层通过后缀索引以微秒级速度拦截六百余个中英文广告追踪域名，并针对不同资源类型返回无害替身响应。</p>
                            <blockquote>通过为空白广告框架返回精简透明文档、为广告脚本返回空桩函数，既能彻底消除页面破图与灰色错误框，又能自然化解绝大多数反屏蔽弹窗检测。</blockquote>
                            <p>在渲染层，引擎优先使用符合内容安全策略的样式表注入机制隐藏已知广告位与浮层遮罩，并自动解除被遮罩锁定的页面滚动条，让用户可以立即流畅阅读正文。</p>
                            <h2>二、智能原生暗色侦测与媒体保护</h2>
                            <p>网页强力暗色适配最容易踩坑的地方，是将原本已经是深色主题的开发者网站错误反色成刺眼白底，或者把正文中的照片、视频与画布扭曲成负片效果。我们的引擎会先采样页面真实背景亮度与色彩方案声明，对原生深色网站自动避让。</p>
                            <figure><img src="/image-placeholder" data-src="/image-wide" alt="架构示意图" width="600" height="400"><figcaption>图 1：延迟加载的高清文章配图在阅读模式中自动解析显示</figcaption></figure>
                            <h3>精准的嵌套媒体防二次反色</h3>
                            <p>对于浅色网页，引擎使用经过调校的暗色滤镜搭配媒体反补偿选择器，并显式排除嵌套图片与全屏视频元素，确保每一张插图与视频画面都保持百分之百的原始色彩与高帧率滑动。</p>
                            <pre><code>// 示例：零知识密钥派生与隔离渲染
                        const syncKey = deriveKey(masterKey, email, "StealthCloud/sync-key/v1");</code></pre>
                            <h2>三、面向中英文混排的沉浸式阅读模式</h2>
                            <p>英文为主的经典正文提取算法在面对中文文章时常常因标点与分词权重偏差导致误判。为此我们加入了中日韩汉字与中文标点加权评分，在独立 Shadow DOM 中呈现无干扰排版，并自动生成文章目录大纲与实时阅读进度条。</p>
                          </article>
                          <aside class="sidebar"><h3>相关推荐</h3><a href="/page">链接一</a><a href="/page">链接二</a><a href="/page">链接三</a></aside>
                        </div>
                        <div id="onetrust-banner-sdk">本网站使用 Cookie 追踪您的跨站行为，请点击同意全部！</div>
                        <script>
                        window.adblockSurrogateOk = (window.canRunAds === true && window.isAdBlockActive === false);
                        fetch('/tracking/pixel?e=pageview').catch(() => {});
                        setTimeout(() => {
                          const late = document.createElement('div');
                          late.className = 'ad-container';
                          late.id = 'late-dynamic-ad';
                          late.textContent = '延迟注入广告';
                          document.body.appendChild(late);
                        }, 180);
                        </script>
                        </body></html>
                        """,
                    "/native-dark-app" => """
                        <!doctype html><html lang="zh-CN" data-theme="dark"><head><meta charset="utf-8">
                        <meta name="color-scheme" content="dark"><title>Native Dark Web App</title>
                        <style>body{margin:0;padding:32px;background:#0d1117;color:#e6edf3;font:16px system-ui;}</style>
                        </head><body><h1>GitHub-Style Native Dark App</h1><p>This app is already dark and must NOT be double-inverted.</p></body></html>
                        """,
                    "/light-photo-page" => """
                        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>Light Photo Page</title>
                        <style>body{margin:0;padding:32px;background:#ffffff;color:#111827;font:16px system-ui;}.row{display:flex;gap:16px;align-items:flex-start;margin-top:16px;}</style>
                        </head><body><h1>Bright White Webpage</h1><p>This light page should turn sleek dark while preserving image, picture, photo-card, and canvas colors without double inversion.</p>
                        <div class="row">
                          <img id="plain-img" src="/image-wide" width="240" height="160">
                          <picture id="pic-wrap"><img id="nested-img" src="/image-wide" width="240" height="160"></picture>
                          <div id="bg-photo-card" class="photo" style="width:200px;height:140px;background-image:url('/image-wide');background-size:cover;padding:8px;"><img id="bg-child-img" src="/image-wide" width="64" height="44"></div>
                          <canvas id="sample-canvas" width="120" height="80"></canvas>
                        </div>
                        <script>const ctx=document.getElementById('sample-canvas').getContext('2d');ctx.fillStyle='#087f69';ctx.fillRect(0,0,120,80);</script>
                        </body></html>
                        """,
                    "/pagead/js/adsbygoogle.js" => "window.realAdScriptLoaded = true;",
                    "/ads/banner.png" => "fake-ad-banner",
                    "/ad_iframe" => "<!doctype html><body>REAL AD IFRAME</body>",
                    "/tracking/pixel" => "ok",
                    "/download" => "synthetic download check",
                    _ => "<!doctype html><title>HTTP fixture</title><h1>" + status + "</h1><a id='download' href='/download'>Download</a>" + (path == "/slowpage" ? "<img src='/slow-resource'>" : "")
                };
                byte[] body = path == "/tile" ? await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.png"), _lifetime.Token) : Encoding.UTF8.GetBytes(html);
                if (path == "/tile") { await Task.Delay(40, _lifetime.Token); extra += "Cache-Control: max-age=600\r\n"; }
                string type = path.StartsWith("/image-") ? "image/svg+xml" : path == "/tile" ? "image/png" : path == "/download" ? "application/octet-stream" : path == "/cached-script" || path.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : "text/html; charset=utf-8";
                byte[] headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}\r\n{extra}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, _lifetime.Token);
                await stream.WriteAsync(body, _lifetime.Token);
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { } // Browser may cancel a request by navigating away.
        catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _listener.Stop();
        await _serving;
        await Task.WhenAll(_requests);
        _lifetime.Dispose();
    }
}
