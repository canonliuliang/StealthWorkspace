using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace StealthWorkspace.Services;

internal static class AboutInfo
{
    internal const string ProductName = "Stealth 私密浏览器";
    internal const string Website = "https://canonliuliang.github.io/StealthWorkspace/";
    internal const string Repository = "https://github.com/canonliuliang/StealthWorkspace";
    internal const string Issues = Repository + "/issues";

    internal static string Status => AppInfo.IsPublic ? "已公开发布" : "未公开发布";
    internal static string VersionSummary => $"{AppInfo.DisplayVersion} · {Status}";
    internal static string LatestPublic => AppInfo.LatestPublicVersion ?? "暂无公开版本记录";
    internal static string SourceState => AppInfo.SourceState switch
    {
        "clean" => "与提交一致", "dirty" => "包含未提交的更改", _ => "无法确认"
    };

    internal static string LocalTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString("yyyy年M月d日 HH:mm:ss zzz", CultureInfo.InvariantCulture);

    private static string UtcTime(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    // Deliberately assembled from build metadata and numeric platform versions only.
    internal static string Diagnostics()
    {
        var fields = new List<string>
        {
            ProductName, $"版本  {AppInfo.DisplayVersion}", $"发布状态  {Status}",
            $"构建时间  {UtcTime(AppInfo.BuildTimeUtc)}", $"最新公开版本  {LatestPublic}"
        };
        if (AppInfo.IsPublic && AppInfo.PublishedAtUtc is { } released) fields.Add($"发布日期  {UtcTime(released)}");
        fields.AddRange([
            $"构建编号  {AppInfo.BuildId}", $"Git 提交  {AppInfo.Commit ?? "无法获取"}", $"源码状态  {SourceState}",
            $"Windows 文件版本  {AppInfo.NumericVersion}", $"构建配置  {AppInfo.BuildConfiguration}",
            $"目标平台  {AppInfo.RuntimeIdentifier}", $"进程架构  {RuntimeInformation.ProcessArchitecture}",
            $"Windows 版本  {Environment.OSVersion.Version}", $".NET 运行时  {Environment.Version}"
        ]);
        return string.Join(Environment.NewLine, fields);
    }

    private static string ReadEmbedded(string resource)
    {
        using var stream = typeof(AppInfo).Assembly.GetManifestResourceStream("StealthWorkspace.About." + resource);
        if (stream == null) return "";
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static readonly Lazy<string[]> Notes = new(() => ChangesFor(ReadEmbedded("Changelog"), AppInfo.ProductVersion));
    internal static IReadOnlyList<string> Changes => Notes.Value;

    internal static string[] ChangesFor(string markdown, string version)
    {
        var result = new List<string>();
        bool current = false;
        using var reader = new StringReader(markdown);
        while (reader.ReadLine() is { } raw)
        {
            string line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                if (current) break;
                string heading = line[3..].TrimStart('[', '*', ' ');
                current = heading.StartsWith(version, StringComparison.Ordinal) &&
                    (heading.Length == version.Length || !char.IsAsciiLetterOrDigit(heading[version.Length]) && heading[version.Length] != '.');
                continue;
            }
            if (!current || !line.StartsWith("- ", StringComparison.Ordinal) && !line.StartsWith("* ", StringComparison.Ordinal)) continue;
            string item = Regex.Replace(line[2..], @"\[([^\]]+)\]\([^)]+\)", "$1")
                .Replace("**", "").Replace("`", "").Trim();
            if (item.Length > 0) result.Add(item);
        }
        return result.ToArray();
    }

    internal sealed record Component(string Name, string Terms, IReadOnlyList<Uri> Links);
    private static readonly Lazy<string> Notices = new(() => ReadEmbedded("Notices"));
    internal static IReadOnlyList<Component> Components()
    {
        var result = new List<Component>();
        foreach (var row in Notices.Value.Split('\n'))
        {
            var columns = row.Trim().Trim('|').Split('|', StringSplitOptions.TrimEntries);
            if (!row.TrimStart().StartsWith('|') || columns.Length != 2 || columns[0] is "Component" or "---") continue;
            var links = Regex.Matches(columns[1], @"https://[^\s|)]+").Select(m => new Uri(m.Value)).ToArray();
            string name = columns[0] switch
            {
                ".NET runtime" => ".NET 运行时",
                "Windows SDK and build tools" => "Windows SDK 与构建工具",
                var text when text.StartsWith("AngleSharp,", StringComparison.Ordinal) => "AngleSharp · HTML 解析",
                var text => text
            };
            string terms = links.Length > 0 ? "" : columns[1] == "Microsoft license terms supplied with the NuGet packages"
                ? "依照 Microsoft 随软件包提供的许可条款。" : columns[1];
            result.Add(new(name, terms, links));
        }
        return result;
    }

    internal static string EmbeddedLicense()
    {
        const string heading = "## AngleSharp license";
        int start = Notices.Value.IndexOf(heading, StringComparison.Ordinal);
        return start < 0 ? "" : Notices.Value[(start + heading.Length)..].Trim();
    }
}
