using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal async Task CheckNativeLinkMenuAsync()
    {
        var core = _hookedCore ?? throw new InvalidOperationException();
        if (!SmokeTest.BrowserAudit || !new Uri(core.Source).IsLoopback) throw new InvalidOperationException("Missing link fixture.");
        await core.ExecuteScriptAsync("""
            (async () => {const row=document.createElement('div'); Object.assign(row.style,
            {position:'fixed',left:'0',top:'0',width:'320px',height:'60px',zIndex:'2147483647',display:'flex',background:'white'});
            const link=()=>{const a=document.createElement('a'); a.href='/target'; a.style.width='80px'; return a};
            const image=()=>{const i=document.createElement('img'); i.src='/image-wide'; i.width=80; i.height=60; return i};
            const a=link(), b=link(), linked=image(), single=image(); a.textContent='fixture link'; b.append(linked);
            row.append(a,b,single); document.body.append(row); await Promise.all([linked.decode(),single.decode()]);})()
            """);
        for (int i = 0; i < 80 && await core.ExecuteScriptAsync("document.querySelector('img[src=\"/image-wide\"]')?.naturalWidth > 0") != "true"; i++)
            await Task.Delay(40);
        await CheckPrefix(40, "在新标签页打开链接", "在新窗口打开链接");
        await CheckPrefix(120, "在新标签页打开链接", "加密保存到媒体库", "在新窗口打开链接");
        await CheckPrefix(200, "新建标签页", "加密保存到媒体库");
        await CheckPrefix(280, "新建标签页");

        async Task CheckPrefix(int x, params string[] expected)
        {
            var ready = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Inspect(CoreWebView2 sender, CoreWebView2ContextMenuRequestedEventArgs args)
            {
                args.Handled = true;
                ready.TrySetResult(args.MenuItems.Select(m => m.Label).ToArray());
            }
            core.ContextMenuRequested += Inspect;
            try
            {
                foreach (var type in new[] { "mousePressed", "mouseReleased" })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", System.Text.Json.JsonSerializer.Serialize(new
                    { type, x, y = 30, button = "right", buttons = type == "mousePressed" ? 2 : 0, clickCount = 1 }));
                var labels = await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
                if (!labels.Take(expected.Length).SequenceEqual(expected))
                    throw new InvalidOperationException("Unexpected native link menu order: " + string.Join(" | ", labels));
                SmokeTest.Report("opening: native menu starts with " + string.Join(" | ", expected));
            }
            finally { core.ContextMenuRequested -= Inspect; }
        }
    }

    internal Task ClickWindowLinkForAuditAsync(string id)
    {
        _pointerPopupTarget = BrowserTarget.Window;
        return ClickAuditAsync(id);
    }
}
