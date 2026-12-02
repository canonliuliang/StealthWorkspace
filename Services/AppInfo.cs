using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace StealthWorkspace.Services;

/// <summary>The running assembly carries its own identity, even after copying or restoring its files.</summary>
public static class AppInfo
{
    private static readonly Lazy<JsonElement> Manifest = new(ReadIdentity);
    private static JsonElement Build => Manifest.Value;

    public static string ProductVersion => Text("productVersion");
    // The assembly version label and the full manifest are generated from the same build stamp.
    public static string DisplayVersion { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Text("displayVersion");
    public static string NumericVersion => Text("numericVersion");
    public static bool IsPublic => Text("releaseStatus") == "published";
    public static string BuildId => Text("buildId");
    public static DateTimeOffset BuildTimeUtc => Build.GetProperty("builtAtUtc").GetDateTimeOffset();
    public static string? Commit => Build.GetProperty("commit").GetString();
    public static string? Branch => Build.GetProperty("branch").GetString();
    public static string SourceState => Text("sourceState");
    public static string BuildConfiguration => Text("configuration");
    public static string RuntimeIdentifier => Text("runtimeIdentifier");
    private static JsonElement Latest => Build.GetProperty("latestPublicRelease");
    public static DateTimeOffset? PublishedAtUtc =>
        IsPublic && Latest.ValueKind == JsonValueKind.Object ? Latest.GetProperty("publishedAtUtc").GetDateTimeOffset() : null;

    public static string? LatestPublicVersion
    {
        get
        {
            if (Latest.ValueKind != JsonValueKind.Object) return null;
            string? version = Latest.GetProperty("productVersion").GetString();
            return version?.StartsWith("RC", StringComparison.Ordinal) == true ? version + " (Preview)" : version;
        }
    }

    public static string BuildStamp => DisplayVersion + " · " + BuildTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);

    private static string Text(string name) => Build.GetProperty(name).GetString()
        ?? throw new InvalidDataException("应用构建信息不完整。");

    private static JsonElement ReadIdentity()
    {
        using var stream = typeof(AppInfo).Assembly.GetManifestResourceStream("StealthWorkspace.BuildManifest.json")
            ?? throw new InvalidDataException("应用缺少内嵌的构建信息。");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }
}
