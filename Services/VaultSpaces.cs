using System.Security.Cryptography;

namespace StealthWorkspace.Services;

internal sealed record VaultSpace(string Id, string Root, string Title)
{
    internal bool IsCurrent => Root.Equals(AppPaths.DataRoot, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The original workspace stays in place. A recovered, unrelated vault gets its own
/// root, browser identity, account session, preferences, and download location.
/// There is deliberately no in-process hot swap of services holding encryption keys.
/// </summary>
internal static class VaultSpaces
{
    internal const string DirectoryName = "Vaults";
    private const string Selection = "selected-space.dat";
    private static readonly byte[] Purpose = "StealthWorkspace.ActiveVault.v1"u8.ToArray();
    internal static bool RestartRequested { get; private set; }

    private static bool Exists(string root) =>
        SafeFileSystem.IsPlainWorkspacePath(root) && new[] { "system_catalog.dat", "system_catalog.dat.bak", "remove.dat", "rotate.dat" }
            .Any(name => File.Exists(Path.Combine(root, name)) && SafeFileSystem.IsPlainWorkspacePath(Path.Combine(root, name)));

    private static string Location(string home, Guid id) => id == Guid.Empty
        ? home : Path.Combine(home, DirectoryName, id.ToString("N"));

    internal static string Resolve(string home)
    {
        try
        {
            string path = Path.Combine(home, Selection);
            if (!File.Exists(path) || !SafeFileSystem.IsPlainWorkspacePath(path)) return home;
            byte[] data = ProtectedData.Unprotect(SafeFileSystem.ReadBoundedFile(path, 4096), Purpose, DataProtectionScope.CurrentUser);
            if (data.Length != 16) return home;
            string root = Location(home, new Guid(data));
            return Exists(root) ? root : home;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { return home; }
    }

    internal static IReadOnlyList<VaultSpace> List(string? home = null)
    {
        home ??= AppPaths.BaseRoot;
        var spaces = new List<VaultSpace> { new("", home, "本机保险箱") };
        string folder = Path.Combine(home, DirectoryName);
        try
        {
            if (Directory.Exists(folder) && SafeFileSystem.IsPlainWorkspacePath(folder))
                foreach (string path in Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase))
                {
                    string key = Path.GetFileName(path);
                    if (Guid.TryParseExact(key, "N", out var id) && id != Guid.Empty && Exists(path))
                        spaces.Add(new(id.ToString("N"), path, "独立保险箱 · " + key[..6].ToUpperInvariant()));
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return spaces;
    }

    internal static VaultSpace Reserve(string? home = null)
    {
        home ??= AppPaths.BaseRoot;
        string root = Location(home, Guid.NewGuid());
        if (Directory.Exists(root)) throw new IOException("无法创建独立的保险箱。");
        SafeFileSystem.EnsureWorkspaceDirectory(root);
        string key = Path.GetFileName(root);
        return new(key, root, "独立保险箱 · " + key[..6].ToUpperInvariant());
    }

    internal static void Select(string home, string key)
    {
        if (List(home).All(space => space.Id != key)) throw new IOException("找不到可切换的保险箱。");
        var id = key.Length == 0 ? Guid.Empty : Guid.ParseExact(key, "N");
        if (!SafeFileSystem.IsPlainWorkspacePath(home)) throw new IOException("无法安全访问保险箱。");
        var data = ProtectedData.Protect(id.ToByteArray(), Purpose, DataProtectionScope.CurrentUser);
        SafeFileSystem.WriteWorkspaceFileAtomically(Path.Combine(home, Selection), data);
        if (!Resolve(home).Equals(Location(home, id), StringComparison.OrdinalIgnoreCase))
            throw new IOException("无法确认目标保险箱。");
    }

    internal static void SwitchTo(VaultSpace space)
    {
        var window = MainWindow.Current ?? throw new InvalidOperationException("窗口已关闭，请重新打开 Stealth。");
        if (space.IsCurrent || VaultService.Instance.IsDecoyMode) return;
        Select(AppPaths.BaseRoot, space.Id);
        RestartRequested = true;
        window.RequestCloseForUpdate();
    }
}
