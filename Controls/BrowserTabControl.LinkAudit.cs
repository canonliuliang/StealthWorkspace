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
            (() => {const a=document.createElement('a'); a.href='/target'; a.textContent='fixture link'; Object.assign(a.style,
            {position:'fixed',left:'0',top:'0',width:'160px',height:'80px',zIndex:'2147483647',display:'block'}); document.body.append(a);})()
            """);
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
                { type, x = 45, y = 30, button = "right", buttons = type == "mousePressed" ? 2 : 0, clickCount = 1 }));
            var labels = await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
            if (labels.Length < 2 || labels[0] != "在新窗口打开链接" || labels[1] != "在新标签页打开链接")
                throw new InvalidOperationException("Unexpected native link menu order: " + string.Join(" | ", labels));
            SmokeTest.Report("opening: native link menu starts with standalone window, then tab; remaining native items=" + (labels.Length - 2));
        }
        finally { core.ContextMenuRequested -= Inspect; }
    }

    internal Task ClickWindowLinkForAuditAsync(string id)
    {
        _pointerPopupTarget = BrowserTarget.Window;
        return ClickAuditAsync(id);
    }
}
