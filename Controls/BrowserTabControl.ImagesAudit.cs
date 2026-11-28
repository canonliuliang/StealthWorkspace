using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private async Task<string> EvaluateReaderAuditAsync(string expression)
    {
        var core = _hookedCore ?? throw new InvalidOperationException();
        int context = _readerTicket != null ? _readerContext : await IsolatedContextAsync(core, ReaderWorld);
        return await EvaluateWorldAsync(core, context, expression);
    }

    internal async Task CheckPageImagesAuditAsync()
    {
        await using var fixture = new BrowserHttpFixture();
        const string root = "document.getElementById('stealth-image-viewer-7b54c4')";
        const string shadow = "globalThis.__stealthReaderShadow";
        async Task RequireAsync(string expression, string description)
        {
            bool passed = await EvaluateReaderAuditAsync(expression) == "true";
            SmokeTest.Report("image reader audit: " + description + "=" + passed);
            if (!passed)
            {
                SmokeTest.Report("image reader state: " + await EvaluateReaderAuditAsync("(()=>{const s=" + shadow + ";const i=s.querySelector('img');return JSON.stringify({counter:s.querySelector('[aria-live]').textContent,width:i.naturalWidth,height:i.naturalHeight,source:i.src,images:Array.from(document.images).map(n=>({src:n.currentSrc,w:n.naturalWidth,h:n.naturalHeight}))});})()"));
                throw new InvalidOperationException(description);
            }
        }
        async Task AwaitReaderClosedAsync()
        {
            for (int i = 0; i < 80 && await EvaluateReaderAuditAsync(root + "!==null") == "true"; i++) await Task.Delay(25);
        }
        foreach (string page in new[] { "/gallery", "/gallery-csp" })
        {
            await NavigateAuditAsync(fixture.Address + page);
            if (page == "/gallery")
            {
                await CheckImageContextAuditAsync();
                var vault = VaultService.Instance;
                var existing = vault.VisibleItems.Select(i => i.Id).ToHashSet();
                var previousJobs = BrowserDownloads.Items.ToHashSet();
                await SavePageImageAsync(fixture.Address + "/image-tall", _hookedCore!.Source, _imageDocumentId, confirm: false);
                await AwaitNewImageJobAsync(previousJobs);
                var saved = vault.VisibleItems.Single(i => !existing.Contains(i.Id));
                try
                {
                    using var image = vault.OpenDecryptedStream(saved);
                    using var reader = new StreamReader(image);
                    if (saved.FileExtension != ".svg" || !reader.ReadToEnd().Contains("height='3200'"))
                        throw new InvalidOperationException("Wrong cached image bytes in the vault");
                    SmokeTest.Report("image reader audit: selected cached image saved directly to vault with original bytes");
                }
                finally { await vault.DeleteItemAsync(saved); }
            }
            await EvaluateReaderAuditAsync("document.documentElement.style.setProperty('overflow-x','auto','important');document.documentElement.style.setProperty('overflow-y','scroll');");
            const string pageState = "JSON.stringify({x:scrollX,y:scrollY,overflow:document.documentElement.style.cssText})";
            string beforeReader = await EvaluateReaderAuditAsync(pageState);
            string status = await OpenPageImagesAsync(fixture.Address + "/image-tall");
            if (status != "opened") throw new InvalidOperationException("Image reader failed to open: " + status);
            if (_hookedCore!.Settings.IsWebMessageEnabled || await EvaluateAuditAsync(
                "document.getElementById('stealth-image-viewer-7b54c4').shadowRoot === null && typeof globalThis.stealthSaveImage === 'undefined'") != "true")
                throw new InvalidOperationException("Reader controls or message binding exposed to page scripts");
            SmokeTest.Report("image reader audit: page has neither shadow access nor save binding; WebView messages disabled");
            for (int i = 0; i < 80; i++)
            {
                if (await EvaluateReaderAuditAsync(shadow + "?.querySelector('img')?.naturalHeight===3200") == "true") break;
                await Task.Delay(25);
            }
            await RequireAsync(shadow + ".querySelector('[aria-live]').textContent==='2 / 3' && " + shadow + ".querySelector('img').naturalHeight===3200",
                page + " starts at requested image and deduplicates sources");
            await RequireAsync("!" + shadow + ".querySelector('[aria-label=加密保存到媒体库]').disabled",
                page + " loaded image can be saved from reader");
            if (page == "/gallery")
            {
                Task<string> Key(string key) => EvaluateReaderAuditAsync(root + ".dispatchEvent(new KeyboardEvent('keydown',{key:'" + key + "',bubbles:true}))");
                await Key("1");
                await RequireAsync(shadow + ".querySelector('img').width===800", "1 displays original dimensions");
                await Key("r");
                await RequireAsync(shadow + ".querySelector('img').parentElement.offsetWidth===3200", "rotation updates the scrollable image bounds");
                await Key("0");
                await RequireAsync(shadow + ".querySelector('[aria-label^=适合窗口]').getAttribute('aria-pressed')==='true'", "0 fits the complete rotated image");
                await Key("r"); await Key("r"); await Key("r"); await Key("w");
                try
                {
                    await _hookedCore.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia",
                        """{"features":[{"name":"forced-colors","value":"active"}]}""");
                    await RequireAsync("matchMedia('(forced-colors: active)').matches && getComputedStyle(" + shadow +
                        ".querySelector('button')).getPropertyValue('--brand').trim()==='Highlight'", "forced colors supply the system keyboard highlight");
                }
                finally { await _hookedCore.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", """{"features":[]}"""); }
            }
            if (page == "/gallery-csp") await CheckReaderSaveGestureAsync(shadow);
            await RequireAsync(shadow + ".querySelector('[aria-label^=按窗口宽度]').getAttribute('aria-pressed')==='true'",
                page + " long image opens at readable width automatically");
            await EvaluateReaderAuditAsync(shadow + ".querySelector('[aria-label^=按窗口宽度]').click()");
            await RequireAsync("(()=>{const s=" + shadow + ";const img=s.querySelector('img');const viewport=s.querySelector('[aria-label^=图片内容]');return img.height>viewport.clientHeight && img.width<=viewport.clientWidth;})()",
                page + " width mode supports scrolling long images");
            await EvaluateReaderAuditAsync(shadow + ".querySelector('[aria-label^=图片内容]').focus()");
            await EvaluateReaderAuditAsync(root + ".dispatchEvent(new KeyboardEvent('keydown',{key:' ',bubbles:true}))");
            await RequireAsync(shadow + ".querySelector('[aria-label^=图片内容]').scrollTop>0", page + " space scrolls the reading viewport");
            await EvaluateReaderAuditAsync(root + ".dispatchEvent(new KeyboardEvent('keydown',{key:'PageDown',bubbles:true}))");
            await Task.Delay(100);
            await RequireAsync(shadow + ".querySelector('[aria-live]').textContent==='3 / 3' && " + shadow + ".querySelector('[aria-label^=下一张]').disabled",
                page + " page-down reaches last image without wrapping");
            await RequireAsync(shadow + ".querySelector('[role=status]').textContent.includes('加载失败')", page + " failed image has a recoverable message");
            await EvaluateReaderAuditAsync(root + ".dispatchEvent(new KeyboardEvent('keydown',{key:'Home',bubbles:true}))");
            await RequireAsync(shadow + ".querySelector('[aria-live]').textContent==='1 / 3'", page + " home returns to first image");
            await EvaluateReaderAuditAsync(root + ".dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}))");
            await AwaitReaderClosedAsync();
            await RequireAsync(root + "===null && document.getElementById('draft').value==='未提交的输入' && document.images.length===4",
                page + " escape removes reader and preserves page images and draft");
            bool restored = beforeReader == await EvaluateReaderAuditAsync(pageState);
            SmokeTest.Report("image reader audit: " + page + " restores exact scroll and inline overflow=" + restored);
            if (!restored) throw new InvalidOperationException("Reader changed original page scrolling");
        }
        await NavigateAuditAsync(fixture.Address + "/gallery-lazy");
        bool untouchedBefore = fixture.CountRequests("/image-lazy-one") == 0 && fixture.CountRequests("/image-lazy-two") == 0;
        await OpenPageImagesAsync(fixture.Address + "/image-lazy-one");
        for (int i = 0; i < 100 && await EvaluateReaderAuditAsync(shadow + ".querySelector('img')?.naturalHeight===3200") != "true"; i++) await Task.Delay(25);
        await RequireAsync(shadow + ".querySelector('[aria-live]').textContent==='1 / 2' && " + shadow + ".querySelector('img').naturalHeight===3200",
            "lazy images resolve declared data sources and keep separate placeholders");
        bool currentOnly = fixture.CountRequests("/image-lazy-one") == 1 && fixture.CountRequests("/image-lazy-two") == 0;
        SmokeTest.Report($"image reader audit: lazy originals unrequested before open={untouchedBefore}; only selected image fetched={currentOnly}");
        if (!untouchedBefore || !currentOnly) throw new InvalidOperationException("Reader eagerly requested lazy originals");
        await EvaluateReaderAuditAsync(root + ".dispatchEvent(new KeyboardEvent('keydown',{key:'ArrowRight',bubbles:true}))");
        for (int i = 0; i < 100 && fixture.CountRequests("/image-lazy-two") == 0; i++) await Task.Delay(25);
        await RequireAsync("Array.from(document.images).every(i=>i.getAttribute('src')==='/image-placeholder')", "lazy page elements are not rewritten by reader");
        await EvaluateReaderAuditAsync(root + ".dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}))");
        await NavigateAuditAsync(fixture.Address + "/page");
        await EvaluateReaderAuditAsync("""
            (() => {
                const host = document.body.appendChild(document.createElement('section'));
                const nested = host.attachShadow({mode:'open'}).appendChild(document.createElement('div'));
                const img = nested.attachShadow({mode:'open'}).appendChild(document.createElement('img'));
                img.src = '/image-tall'; img.width = 150; img.height = 300;
            })()
            """);
        await OpenPageImagesAsync();
        await RequireAsync(shadow + ".querySelector('[aria-live]').textContent==='1 / 1'", "reader finds image inside nested open shadow roots");
        await EvaluateReaderAuditAsync(root + ".dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}))");
        await OpenPageImagesAsync(fixture.Address + "/image-wide");
        await RequireAsync(shadow + ".querySelector('[aria-live]').textContent==='1 / 2'", "reader opens requested context image absent from the document");
        await EvaluateReaderAuditAsync(root + ".dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',bubbles:true}))");
    }

    private async Task CheckReaderSaveGestureAsync(string shadow)
    {
        if (_hookedCore is not { } core || !Uri.TryCreate(core.Source, UriKind.Absolute, out var uri) || !uri.IsLoopback)
            throw new InvalidOperationException("Reader save gesture restricted to fixture");
        var vault = VaultService.Instance;
        var existing = vault.VisibleItems.Select(i => i.Id).ToHashSet();
        await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", System.Text.Json.JsonSerializer.Serialize(new
        {
            contextId = _readerContext, expression = "Promise.allSettled((" + shadow + ").host.getAnimations().map(a=>a.finished))", awaitPromise = true
        }));

        const string save = ".querySelector('[aria-label=加密保存到媒体库]')";
        async Task KeyAsync(string key, string code, int vk, string text = "")
        {
            foreach (string type in new[] { "keyDown", "keyUp" })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", System.Text.Json.JsonSerializer.Serialize(new
                {
                    type, key, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, text = type == "keyDown" ? text : ""
                }));
        }
        foreach (string gesture in new[] { "Enter", "Space", "pointer" })
        {
            var previousJobs = BrowserDownloads.Items.ToHashSet();
            _browserControl?.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            await EvaluateReaderAuditAsync("window.auditSaveClick=false;" + shadow + save +
                ".addEventListener('click',e=>window.auditSaveClick=e.isTrusted,{once:true})");
            if (gesture == "pointer")
            {
                string buttonPoint = await EvaluateReaderAuditAsync("(()=>{const s=" + shadow + ";const b=s" + save +
                    ";const r=b.getBoundingClientRect();const x=r.x+r.width/2,y=r.y+r.height/2;return {x,y,hit:s.elementFromPoint(x,y)===b};})()");
                using var point = System.Text.Json.JsonDocument.Parse(buttonPoint);
                if (!point.RootElement.GetProperty("hit").GetBoolean()) throw new InvalidOperationException("Reader save button cannot receive pointer input");
                foreach (string type in new[] { "mousePressed", "mouseReleased" })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", System.Text.Json.JsonSerializer.Serialize(new
                    {
                        type, x = point.RootElement.GetProperty("x").GetDouble(), y = point.RootElement.GetProperty("y").GetDouble(),
                        button = "left", buttons = type == "mousePressed" ? 1 : 0, clickCount = 1
                    }));
            }
            else
            {
                // Start on the previous toolbar control and reach Save by Tab,
                // the same route a keyboard user follows in the native dialog.
                await EvaluateReaderAuditAsync(shadow + save + ".previousElementSibling.focus()");
                await KeyAsync("Tab", "Tab", 9);
                string focused = await EvaluateReaderAuditAsync("document.hasFocus() && (" + shadow + ").activeElement===" + shadow + save);
                if (focused != "true") throw new InvalidOperationException("Tab did not focus the reader save button in its shadow root");
                if (gesture == "Enter") await KeyAsync("Enter", "Enter", 13, "\r");
                else await KeyAsync(" ", "Space", 32, " ");
            }
            Microsoft.UI.Xaml.Controls.Button? confirm = null;
            for (int i = 0; i < 100 && confirm == null; i++)
            {
                await Task.Delay(50);
                confirm = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)
                    .Select(popup => ImageExperienceAcceptance.FindConfirm(popup.Child, "加密保存")).FirstOrDefault(b => b != null);
            }
            bool clicked = await EvaluateReaderAuditAsync("window.auditSaveClick===true") == "true";
            if (!clicked || confirm == null || vault.VisibleItems.Count != existing.Count)
            {
                string bridge = await EvaluateReaderAuditAsync("({binding:typeof globalThis.stealthSaveImage,reader:!!globalThis.__stealthReaderShadow})");
                throw new InvalidOperationException($"Reader {gesture} must await native confirmation; trustedClick={clicked}; foregroundTab={IsForegroundTab}; pending={_imageSavePending}; ticket={_readerTicket != null}; bridge={bridge}");
            }
            MediaAcceptance.Invoke(confirm);
            await AwaitNewImageJobAsync(previousJobs);
            var item = vault.VisibleItems.Single(i => !existing.Contains(i.Id));
            using (var reader = new StreamReader(vault.OpenDecryptedStream(item)))
                if (!reader.ReadToEnd().Contains("height='3200'")) throw new InvalidOperationException("Reader saved a different image");
            await vault.DeleteItemAsync(item);
            SmokeTest.Report($"image reader audit: trusted {gesture}, native confirmation and decrypted original on CSP page");
        }
    }

    private static async Task AwaitNewImageJobAsync(HashSet<Models.BrowserDownloadItem> previousJobs)
    {
        await WaitForResourceAuditAsync(() => BrowserDownloads.Items.Any(item => !previousJobs.Contains(item)), "image added to download queue");
        await AwaitResourceJobsAsync(BrowserDownloads.Items.Where(item => !previousJobs.Contains(item)).ToArray());
    }

    private async Task CheckImageContextAuditAsync()
    {
        var core = _hookedCore ?? throw new InvalidOperationException("Image context core missing");
        if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var site) || !site.IsLoopback)
            throw new InvalidOperationException("Context gesture restricted to fixture");
        var ready = new TaskCompletionSource<bool>();
        void Requested(Microsoft.Web.WebView2.Core.CoreWebView2 sender, Microsoft.Web.WebView2.Core.CoreWebView2ContextMenuRequestedEventArgs args)
        {
            SmokeTest.Report("image native menu labels: " + string.Join(" | ", args.MenuItems.Select(item => item.Label)));
            args.Handled = true;
            ready.TrySetResult(args.MenuItems.Any(item => item.Label == "在图片阅读器中查看") &&
                args.MenuItems.Any(item => item.Label == "加密保存到媒体库"));
        }
        core.ContextMenuRequested += Requested;
        try
        {
            var pointJson = await EvaluateReaderAuditAsync("(()=>{const i=document.querySelector('[src=\"/image-tall\"]');i.scrollIntoView({block:'start'});const r=i.getBoundingClientRect();return {x:r.x+r.width/2,y:Math.max(0,r.y)+40};})()");
            using var point = System.Text.Json.JsonDocument.Parse(pointJson);
            foreach (string type in new[] { "mousePressed", "mouseReleased" })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", System.Text.Json.JsonSerializer.Serialize(new
                {
                    type, x = point.RootElement.GetProperty("x").GetDouble(), y = point.RootElement.GetProperty("y").GetDouble(),
                    button = "right", buttons = type == "mousePressed" ? 2 : 0, clickCount = 1
                }));
            bool present = await ready.Task.WaitAsync(TimeSpan.FromSeconds(4));
            SmokeTest.Report("image reader audit: native image context menu contains reader=" + present);
            if (!present) throw new InvalidOperationException("Native image reader menu missing");
        }
        finally { core.ContextMenuRequested -= Requested; }
    }
}
