using Microsoft.Web.WebView2.Core;

namespace StealthWorkspace.Services;

internal static class BrowserSiteData
{
    internal static async Task ClearSiteAccountAsync(CoreWebView2 core, Uri page, Func<bool> canContinue)
    {
        if (page.Scheme is not ("http" or "https") || page.Host.Length == 0)
            throw new ArgumentException("A web origin is required.", nameof(page));
        if (!canContinue()) throw new OperationCanceledException();
        // The engine owns these stores. Keep other origins intact, including
        // independently partitioned embedded content belonging to another site.
        string origin = page.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        await core.CallDevToolsProtocolMethodAsync("Storage.clearDataForOrigin",
            System.Text.Json.JsonSerializer.Serialize(new { origin, storageTypes = "local_storage,indexeddb,cache_storage,service_workers,file_systems,websql" }));
        if (!canContinue()) throw new OperationCanceledException();
        await ClearSessionStorageAsync(core, origin);
        if (!canContinue()) throw new OperationCanceledException();
        await DeleteCookiesForHostAsync(core, page.IdnHost, canContinue);
        if (!canContinue()) throw new OperationCanceledException();
    }

    internal static async Task ClearOfflineDataForOriginAsync(CoreWebView2 core, Uri page)
    {
        if (page.Scheme is not ("http" or "https") || string.IsNullOrEmpty(page.Host))
            throw new ArgumentException("A web origin is required.", nameof(page));
        string origin = page.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        await ClearSessionStorageAsync(core, origin);
        await core.CallDevToolsProtocolMethodAsync("Storage.clearDataForOrigin",
            System.Text.Json.JsonSerializer.Serialize(new { origin, storageTypes = "local_storage,indexeddb,cache_storage" })).AsTask();
    }

    private static Task ClearSessionStorageAsync(CoreWebView2 core, string origin) =>
        core.CallDevToolsProtocolMethodAsync("DOMStorage.clear", System.Text.Json.JsonSerializer.Serialize(new
        { storageId = new { securityOrigin = origin, isLocalStorage = false } })).AsTask();

    // CacheStorage belongs to web apps and can contain the only offline copy.
    internal static Task ClearHttpCacheAsync(CoreWebView2 core) =>
        core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache).AsTask();

    internal static bool CookieBelongsToHost(string cookieDomain, string host)
    {
        // A leading dot denotes a domain cookie. A host-only cookie on the
        // parent does not belong to a child host, nor do substring lookalikes.
        bool domainCookie = cookieDomain.StartsWith('.');
        string domain = cookieDomain.TrimStart('.').TrimEnd('.');
        host = host.TrimEnd('.');
        return domain.Length != 0 && host.Length != 0 &&
            (host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
             (domainCookie && host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)));
    }

    internal static Task<int> DeleteCookiesForHostAsync(CoreWebView2 core, string host, Func<bool> canContinue) =>
        DeleteMatchingCookiesAsync(core, cookie => CookieBelongsToHost(cookie.Domain, host), canContinue);

    internal static async Task<int> DeleteMatchingCookiesAsync(CoreWebView2 core, Func<CoreWebView2Cookie, bool> matches, Func<bool> canContinue)
    {
        // Query the engine, not a lazily populated flyout collection. Fetch all
        // paths so cookies scoped to /account are cleared even from the homepage.
        var cookies = await core.CookieManager.GetCookiesAsync(string.Empty);
        if (!canContinue()) return 0;
        var targets = cookies.Where(matches)
            .Select(cookie => (cookie.Name, cookie.Domain, cookie.Path)).ToHashSet();
        foreach (var cookie in cookies)
        {
            if (!matches(cookie)) continue;
            core.CookieManager.DeleteCookie(cookie);
        }
        // DeleteCookie posts to the network process and has no completion event.
        // A same-tick GetCookiesAsync can still return the old snapshot. Confirm
        // the specific deletion before telling the user it has completed.
        for (int attempt = 0; attempt < 20 && targets.Count != 0; attempt++)
        {
            await Task.Delay(50);
            if (!canContinue()) return 0;
            var remaining = await core.CookieManager.GetCookiesAsync(string.Empty);
            if (!remaining.Any(cookie => targets.Contains((cookie.Name, cookie.Domain, cookie.Path)))) return targets.Count;
        }
        if (targets.Count != 0) throw new InvalidOperationException("Cookie deletion not confirmed");
        return 0;
    }
}
