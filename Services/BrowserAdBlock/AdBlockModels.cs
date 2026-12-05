using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace StealthWorkspace.Services.BrowserAdBlock;

public enum AdBlockLevel
{
    Off = 0,
    Standard = 1,
    Aggressive = 2
}

public enum AdBlockCategory
{
    None = 0,
    Ad = 1,
    Tracker = 2,
    Miner = 3,
    Annoyance = 4,
    Custom = 5
}

[Flags]
public enum AdBlockResourceKind
{
    None = 0,
    Document = 1 << 0,
    Subdocument = 1 << 1,
    Script = 1 << 2,
    Image = 1 << 3,
    Stylesheet = 1 << 4,
    XmlHttpRequest = 1 << 5,
    Font = 1 << 6,
    Media = 1 << 7,
    Ping = 1 << 8,
    WebSocket = 1 << 9,
    Other = 1 << 10,
    All = Document | Subdocument | Script | Image | Stylesheet | XmlHttpRequest | Font | Media | Ping | WebSocket | Other
}

public readonly record struct AdBlockMatchResult(
    bool Blocked,
    AdBlockCategory Category,
    string MatchedRule,
    long EstimatedBytesSaved,
    bool IsException = false)
{
    public static readonly AdBlockMatchResult Allowed = new(false, AdBlockCategory.None, string.Empty, 0, false);
}

public sealed record AdBlockValidationReport(
    int NetworkRuleCount,
    int ExceptionRuleCount,
    int CosmeticRuleCount,
    IReadOnlyList<string> Warnings);

internal sealed class AdBlockNetworkRule
{
    public required string Raw { get; init; }
    public bool IsException { get; init; }
    public bool IsImportant { get; init; }
    public AdBlockCategory Category { get; init; } = AdBlockCategory.Custom;
    public string? DomainAnchor { get; init; } // from ||example.com^
    public string? SubstringPattern { get; init; } // fast lowercase substring check
    public string[]? WildcardTokens { get; init; } // ordered wildcard segments when '*' present
    public bool ThirdPartyOnly { get; init; }
    public bool FirstPartyOnly { get; init; }
    public AdBlockResourceKind ResourceTypes { get; init; } = AdBlockResourceKind.All;
    public HashSet<string>? IncludeDomains { get; init; }
    public HashSet<string>? ExcludeDomains { get; init; }
}

internal sealed class AdBlockCosmeticRule
{
    public required string Raw { get; init; }
    public required string Selector { get; init; }
    public bool IsException { get; init; }
    public HashSet<string>? IncludeDomains { get; init; }
    public HashSet<string>? ExcludeDomains { get; init; }
}

public sealed class AdBlockTabStats
{
    private int _networkBlocked;
    private int _trackersBlocked;
    private int _cosmeticHidden;
    private long _estimatedBytesSaved;
    private readonly ConcurrentDictionary<string, int> _domainHits = new(StringComparer.OrdinalIgnoreCase);

    public int NetworkBlocked => Volatile.Read(ref _networkBlocked);
    public int TrackersBlocked => Volatile.Read(ref _trackersBlocked);
    public int CosmeticHidden => Volatile.Read(ref _cosmeticHidden);
    public int TotalBlocked => NetworkBlocked + CosmeticHidden;
    public long EstimatedBytesSaved => Interlocked.Read(ref _estimatedBytesSaved);

    public void Reset()
    {
        Interlocked.Exchange(ref _networkBlocked, 0);
        Interlocked.Exchange(ref _trackersBlocked, 0);
        Interlocked.Exchange(ref _cosmeticHidden, 0);
        Interlocked.Exchange(ref _estimatedBytesSaved, 0);
        _domainHits.Clear();
    }

    public void RecordNetworkBlock(string host, AdBlockCategory category, long estimatedBytes)
    {
        Interlocked.Increment(ref _networkBlocked);
        if (category == AdBlockCategory.Tracker)
            Interlocked.Increment(ref _trackersBlocked);
        if (estimatedBytes > 0)
            Interlocked.Add(ref _estimatedBytesSaved, estimatedBytes);
        if (!string.IsNullOrWhiteSpace(host))
            _domainHits.AddOrUpdate(host.Trim().ToLowerInvariant(), 1, static (_, c) => c + 1);
    }

    public void SetCosmeticHidden(int count)
    {
        if (count < 0) count = 0;
        Interlocked.Exchange(ref _cosmeticHidden, count);
    }

    public IReadOnlyList<(string Host, int Count)> GetTopBlockedDomains(int maxCount = 12) =>
        _domainHits
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .Select(kv => (kv.Key, kv.Value))
            .ToArray();
}
