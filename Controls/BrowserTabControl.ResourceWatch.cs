using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private static readonly Lazy<string> ResourceWatchScript = new(() => LoadResourceScript("BrowserResourceWatch.js"));

    private void UpdateResourceWatch()
    {
        if (_resourcePane is not { } pane || !CanPickPageResources || _hookedCore is not { } core)
        {
            _resourcePane?.Suspend();
            StopResourceWatch();
            return;
        }
        if (_resourceWatch != null) return;
        _resourceWatch = CancellationTokenSource.CreateLinkedTokenSource(ResourceDocumentToken);
        _ = WatchPageResourcesAsync(core, pane, _resourceWatch);
    }

    private void StopResourceWatch()
    {
        var watch = _resourceWatch;
        _resourceWatch = null;
        watch?.Cancel();
    }

    // Only the open, foreground pane subscribes. No page addresses or headers cross this binding.
    private async Task WatchPageResourcesAsync(CoreWebView2 core, BrowserResourcePicker pane, CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        string name = "stealthResources_" + Guid.NewGuid().ToString("N");
        CoreWebView2DevToolsProtocolEventReceiver? receiver = null;
        int contextId = 0;
        bool bound = false;
        void Changed(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
        {
            if (token.IsCancellationRequested || !CanPickPageResources || pane != _resourcePane) return;
            using var json = JsonDocument.Parse(args.ParameterObjectAsJson);
            var data = json.RootElement;
            if (data.GetProperty("name").GetString() == name && data.GetProperty("executionContextId").GetInt32() == contextId)
                pane.NotifyPageChanged();
        }

        try
        {
            await ResourceProtocolAsync(core, "Runtime.enable", new { }, token);
            contextId = await IsolatedContextAsync(core, "StealthWorkspace.CollectionChanges");
            token.ThrowIfCancellationRequested();
            receiver = core.GetDevToolsProtocolEventReceiver("Runtime.bindingCalled");
            receiver.DevToolsProtocolEventReceived += Changed;
            await ResourceProtocolAsync(core, "Runtime.addBinding", new { name, executionContextId = contextId }, CancellationToken.None);
            bound = true;
            token.ThrowIfCancellationRequested();
            await EvaluateWorldAsync(core, contextId, $"{ResourceWatchScript.Value}({JsonSerializer.Serialize(name)})");
            if (!token.IsCancellationRequested) pane.NotifyPageChanged();
            await Task.Delay(Timeout.Infinite, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) AppLog.Warn("网页收藏自动刷新暂不可用：" + ex.GetType().Name);
        }
        finally
        {
            if (receiver != null)
            {
                try { receiver.DevToolsProtocolEventReceived -= Changed; } catch { /* WebView already released. */ }
            }
            if (bound && !_isDisposed && ReferenceEquals(_hookedCore, core))
            {
                // A new pane may already belong to this document. Each watcher releases only its own binding.
                try { await EvaluateWorldAsync(core, contextId, $"globalThis[{JsonSerializer.Serialize(name + "_stop")}]?.()"); }
                catch { /* Previous document may already be gone. */ }
                try { await ResourceProtocolAsync(core, "Runtime.removeBinding", new { name }, CancellationToken.None, 4); }
                catch { /* The engine may already be closing. */ }
            }
            if (ReferenceEquals(_resourceWatch, lifetime)) _resourceWatch = null;
            lifetime.Dispose();
        }
    }
}
