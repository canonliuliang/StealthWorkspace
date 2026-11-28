param(
    [Parameter(Mandatory)][string]$BaselineRoot,
    [string]$OutputDirectory,
    [switch]$Competition
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
$baseline = (Resolve-Path -LiteralPath $BaselineRoot).Path
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $repoRoot ('artifacts\browser-performance-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Use a new output directory; stale measurements must not be overwritten.' }
$repoPrefix = $repoRoot.TrimEnd('\') + '\'
$artifactPrefix = (Join-Path $repoRoot 'artifacts').TrimEnd('\') + '\'
if ($output.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase) -and
    !$output.StartsWith($artifactPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Inside the repository, generated benchmark source must stay under artifacts so it cannot enter the app build.'
}
foreach ($source in @('Services\BrowserAddress.cs', 'Services\BrowserAddressSuggestions.cs', 'Services\SettingsService.cs')) {
    if (!(Test-Path -LiteralPath (Join-Path $baseline $source) -PathType Leaf)) { throw "Missing baseline source: $source" }
}
$settingsText = [IO.File]::ReadAllText((Join-Path $baseline 'Services\SettingsService.cs'))
if ($settingsText -notmatch 'public\s+(ImmutableList|List)<BookmarkItem>\s+Bookmarks') {
    throw 'Unknown baseline bookmark collection. Verify its production type before measuring.'
}
$baselineStorage = $Matches[1]
$hasEdit = [IO.File]::ReadAllText((Join-Path $baseline 'Services\BrowserAddressSuggestions.cs')).Contains('class EditSession')
$hasFilter = Test-Path -LiteralPath (Join-Path $baseline 'Services\BookmarkFilter.cs')
New-Item -ItemType Directory -Path $output | Out-Null
$sourceHashes = foreach ($source in @('Services\BrowserAddress.cs', 'Services\BrowserAddressSuggestions.cs')) {
    [PSCustomObject]@{
        Source = $source
        BaselineSha256 = (Get-FileHash -LiteralPath (Join-Path $baseline $source) -Algorithm SHA256).Hash
        CurrentSha256 = (Get-FileHash -LiteralPath (Join-Path $repoRoot $source) -Algorithm SHA256).Hash
    }
}
$sourceHashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'source-hashes.json') -Encoding utf8

# Compile the original and current implementations in the same process. No app,
# WebView, user profile, DPAPI settings, network service or package is involved.
# DTO shapes below match the properties used by these algorithms; the production
# BrowserAddressSuggestion and both current algorithms are compiled directly.
$utf8 = [Text.UTF8Encoding]::new($false)
foreach ($name in @('BrowserAddress', 'BrowserAddressSuggestions')) {
    $source = [IO.File]::ReadAllText((Join-Path $baseline "Services\$name.cs"))
    $source = "using StealthWorkspace.Services;`n" + $source.Replace('namespace StealthWorkspace.Services;', 'namespace Baseline.Services;')
    [IO.File]::WriteAllText((Join-Path $output "Baseline.$name.cs"), $source, $utf8)
}
if ($hasFilter) {
    $source = [IO.File]::ReadAllText((Join-Path $baseline 'Services\BookmarkFilter.cs'))
    $source = "using StealthWorkspace.Services;`n" + $source.Replace('namespace StealthWorkspace.Services;', 'namespace Baseline.Services;')
    [IO.File]::WriteAllText((Join-Path $output 'Baseline.BookmarkFilter.cs'), $source, $utf8)
}
$defines = (@(if ($hasFilter) { 'BASELINE_FILTER' }; if ($hasEdit) { 'BASELINE_EDIT' }) -join ';')
$addressSource = [Security.SecurityElement]::Escape((Join-Path $repoRoot 'Services\BrowserAddress.cs'))
$suggestionSource = [Security.SecurityElement]::Escape((Join-Path $repoRoot 'Services\BrowserAddressSuggestions.cs'))
$modelSource = [Security.SecurityElement]::Escape((Join-Path $repoRoot 'Models\BrowserAddressSuggestion.cs'))
$filterSource = [Security.SecurityElement]::Escape((Join-Path $repoRoot 'Services\BookmarkFilter.cs'))
$project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><DefineConstants>$defines</DefineConstants></PropertyGroup>
  <ItemGroup>
    <Compile Include="$addressSource" Link="Current.BrowserAddress.cs" />
    <Compile Include="$suggestionSource" Link="Current.BrowserAddressSuggestions.cs" />
    <Compile Include="$modelSource" Link="BrowserAddressSuggestion.cs" />
    <Compile Include="$filterSource" Link="BookmarkFilter.cs" />
  </ItemGroup>
</Project>
"@
[IO.File]::WriteAllText((Join-Path $output 'Performance.csproj'), $project, $utf8)
$program = @'
using System.Diagnostics;
using System.Collections.Immutable;
using System.Text.Json;
using StealthWorkspace.Models;
using StealthWorkspace.Services;

internal static class Program
{
    private static readonly Func<string, string> Search = q => "https://search.invalid/?q=" + Uri.EscapeDataString(q);
    private static IReadOnlyList<BrowserAddressSuggestion> Legacy(string q, IEnumerable<BookmarkItem> b, HistorySessionItem[] h) =>
        Baseline.Services.BrowserAddressSuggestions.Get(q, b, h, Search);
    private static IReadOnlyList<BrowserAddressSuggestion> Current(string q, IEnumerable<BookmarkItem> b, HistorySessionItem[] h) =>
        BrowserAddressSuggestions.Get(q, b, h, Search);

    private static void Main(string[] args)
    {
        var history = new[] {
            new HistorySessionItem { Title = "最近查看", Url = "https://example.test/gallery" },
            new HistorySessionItem { Title = "History", Url = "https://example.test/Comic" }
        };
        var edges = new[] {
            new BookmarkItem { Title = "图片索引", Url = "https://example.test/gallery" },
            new BookmarkItem { Title = "unsafe", Url = "javascript:alert(1)" },
            new BookmarkItem { Title = "Upper", Url = "HTTPS://EXAMPLE.TEST:443/Comic?id=ABC" },
            new BookmarkItem { Title = "Lower", Url = "https://example.test/comic?id=abc" },
            new BookmarkItem { Title = "Malformed", Url = "https://" },
            new BookmarkItem { Title = "", Url = "https://example.test/empty-name" }
        };
        int checkedQueries = 0;
        void Equivalent(string query, BookmarkItem[] bookmarks)
        {
            string before = JsonSerializer.Serialize(Legacy(query, bookmarks, history));
            string after = JsonSerializer.Serialize(Current(query, bookmarks, history));
            if (before != after) throw new InvalidOperationException("Suggestions changed for synthetic query: " + query);
            checkedQueries++;
        }
        foreach (string query in new[] { "", "9", "最近", "gallery", "Comic", "unsafe", "https://example.test", "no-match", "  图片  ", "javascript:alert(1)" })
            Equivalent(query, edges);
        string[] addresses = {
            "HTTPS://EXAMPLE.TEST:443/Comic?id=ABC", "https://example.test/Comic?id=ABC",
            "https://example.test/Comic?id=abc", "https://example.test/comic?id=ABC",
            "https://bücher.test/path#A", "https://xn--bcher-kva.test/path#A", "https://bücher.test/path#a",
            "https://user:pass@example.test/path", "https://other:pass@example.test/path", "not a URI"
        };
        int checkedPairs = 0;
        foreach (string a in addresses)
        foreach (string b in addresses)
        {
            bool expected = Baseline.Services.BrowserAddress.SamePage(a, b);
            if (BrowserAddress.SamePage(a, b) != expected ||
                (Uri.TryCreate(a, UriKind.Absolute, out var parsed) && BrowserAddress.SamePage(parsed, b) != expected))
                throw new InvalidOperationException("Bookmark address identity changed");
            checkedPairs++;
        }

        // An edit can narrow a partial result, erase a prefix, change case, cross
        // a surrogate boundary or continue after another tab edited the library.
        var adversarial = Enumerable.Range(0, 12000).Select(i => new BookmarkItem {
            Title = i % 907 == 0 ? "Rare road " + i : "杂志 " + i,
            Url = i % 1814 == 0 ? "https://same.test/" : i % 605 == 0 ? "https://user:pw@example.test/" :
                "https://fixture.test/gallery/" + i
        }).ToImmutableList();
        var editCheck = new BrowserAddressSuggestions.EditSession();
        foreach (string word in new[] { "road", "road 9", "road 90", "Road", "杂志 990", "杂志 9", "杂志 9999",
            "road", "road 907", "", "𐐀", "🚲", "gallery/11", "gallery/1111", "misc" })
        {
            foreach (int n in Enumerable.Range(1,word.Length).Append(word.Length))
            {
                string prefix = word[..n];
                var expected = Legacy(prefix, adversarial, history);
                var actual = BrowserAddressSuggestions.Get(prefix, adversarial, history, Search, editCheck);
                if (JsonSerializer.Serialize(expected) != JsonSerializer.Serialize(actual))
                    throw new InvalidOperationException("Partial bookmark scan changed a suggestion after an edit.");
                checkedQueries++;
            }
            if (word == "杂志 9") adversarial = adversarial.Insert(0,new BookmarkItem { Title = "杂志 9999", Url = "https://new.test/" });
        }

        var measurements = new List<object>();
        var typing = new List<object>();
        var firstTyping = new List<object>();
        var flyout = new List<object>();
        foreach (int count in new[] { 200, 10_000, 50_000 })
        {
            var bookmarks = Enumerable.Range(0, count).Select(i => new BookmarkItem {
                Title = "Synthetic bookmark " + i, Url = "https://fixture.test/Collection/" + i + "?item=Image#Page"
            }).ToArray();
            var snapshot = bookmarks.ToImmutableList();
            IReadOnlyList<BookmarkItem> original = args[1] == "List" ? bookmarks.ToList() : snapshot;
            // This is the r15 flyout predicate and eager array copied on each TextChanged.
            BookmarkItem[] OriginalFilter(string query) => original.Where(item => query.Length == 0 ||
                item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) || item.Url.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var (scenario, keys) in new[] {
                ("open", new[] { "" }),
                ("bookmarks by title", new[] { "", "5", "50", "500", "5000" }),
                ("edit search", new[] { "", "rare", "rare2", "rare", "image", "IMAGE", "" })
            })
            {
                IReadOnlyList<BookmarkItem> Sequence(bool baseline)
                {
                    var filter = baseline ? null : new BookmarkFilter();
                    IReadOnlyList<BookmarkItem> rows = [];
#if BASELINE_FILTER
                    var oldFilter = baseline ? new Baseline.Services.BookmarkFilter() : null;
                    foreach (var key in keys) rows = baseline ? oldFilter!.Filter(snapshot, key) : filter!.Filter(snapshot, key);
#else
                    foreach (var key in keys) rows = baseline ? OriginalFilter(key) : filter!.Filter(snapshot, key);
#endif
                    return rows;
                }
                var check = new BookmarkFilter();
                foreach (var key in keys)
                    if (!check.Filter(snapshot, key).SequenceEqual(OriginalFilter(key))) throw new InvalidOperationException("Flyout results changed");
                var result = Measure(() => Sequence(true), () => Sequence(false));
                flyout.Add(new { bookmarks = count, scenario, result });
                Console.WriteLine($"Flyout {scenario} / {count} bookmarks: {result}");
            }
#if BASELINE_FILTER
            IReadOnlyList<BookmarkItem> FirstFilter(bool baseline)
            {
                var fresh = snapshot.SetItem(0, new BookmarkItem { Title = snapshot[0].Title, Url = snapshot[0].Url });
                return baseline ? new Baseline.Services.BookmarkFilter().Filter(fresh, "no-such-entry") :
                    new BookmarkFilter().Filter(fresh, "no-such-entry");
            }
            var cold = Measure(() => FirstFilter(true), () => FirstFilter(false));
            flyout.Add(new { bookmarks = count, scenario = "first filter on fresh snapshot", result = cold });
            Console.WriteLine($"First filter (includes fresh view) / {count}: {cold}");
#endif
            foreach (string phrase in new[] { "technical report 2026", "bookmark " + (count - 1), "collection/" + (count - 1) + "?item=image" })
            {
                string[] prefixes = Enumerable.Range(1, phrase.Length).Select(n => phrase[..n]).ToArray();
                IReadOnlyList<BrowserAddressSuggestion> Sequence(bool baseline, IReadOnlyList<BookmarkItem> input)
                {
                    BrowserAddressSuggestions.EditSession? edit = null;
                    IReadOnlyList<BrowserAddressSuggestion> CurrentPrefix(string prefix)
                    {
                        edit = BrowserAddressSuggestions.ForBookmarkCount(input.Count, edit);
                        return BrowserAddressSuggestions.Get(prefix, input, history, Search, edit);
                    }
                    IReadOnlyList<BrowserAddressSuggestion> rows = [];
#if BASELINE_EDIT
                    var legacyEdit = baseline && count >= 256 ? new Baseline.Services.BrowserAddressSuggestions.EditSession() : null;
                    foreach (var prefix in prefixes)
                        rows = baseline ? Baseline.Services.BrowserAddressSuggestions.Get(prefix, input, history, Search, legacyEdit) :
                            CurrentPrefix(prefix);
#else
                    foreach (var prefix in prefixes)
                        rows = baseline ? Baseline.Services.BrowserAddressSuggestions.Get(prefix, input, history, Search) :
                            CurrentPrefix(prefix);
#endif
                    return rows;
                }

                var edit = new BrowserAddressSuggestions.EditSession();
                foreach (var prefix in prefixes)
                {
                    var expected = Baseline.Services.BrowserAddressSuggestions.Get(prefix, original, history, Search);
                    var actual = BrowserAddressSuggestions.Get(prefix, snapshot, history, Search, edit);
                    if (JsonSerializer.Serialize(expected) != JsonSerializer.Serialize(actual))
                        throw new InvalidOperationException("Typing changed results for synthetic input: " + prefix);
                    checkedQueries++;
                }
                var result = Measure(() => Sequence(true, original), () => Sequence(false, snapshot));
                typing.Add(new { bookmarks = count, phrase, keys = prefixes.Length, result.samples, result.baselineMedianMs,
                    result.currentMedianMs, result.baselineP95Ms, result.currentP95Ms, result.baselineAllocatedBytes, result.currentAllocatedBytes, result.pairs });
                Console.WriteLine($"Warm typing {prefixes.Length} keys / {count} bookmarks / {phrase}: {result}");

                Func<IReadOnlyList<BrowserAddressSuggestion>> PrepareFirst(bool baseline)
                {
                    // Replacing the first row creates a new identity with the same tree shape
                    // and contents. The snapshot has never been seen by either weak table.
                    // Fixture creation and this closure occur outside the allocation/time sample.
                    var fresh = snapshot.SetItem(0, new BookmarkItem { Title = snapshot[0].Title, Url = snapshot[0].Url });
                    IReadOnlyList<BookmarkItem> input = baseline && args[1] == "List" ? fresh.ToList() : fresh;
                    return () => Sequence(baseline, input);
                }
                if (JsonSerializer.Serialize(PrepareFirst(true)()) != JsonSerializer.Serialize(PrepareFirst(false)()))
                    throw new InvalidOperationException("First typing results changed for synthetic input: " + phrase);
                var first = MeasurePrepared(() => PrepareFirst(true), () => PrepareFirst(false));
                firstTyping.Add(new { bookmarks = count, phrase, keys = prefixes.Length, first.samples, first.baselineMedianMs,
                    first.currentMedianMs, first.baselineP95Ms, first.currentP95Ms, first.baselineAllocatedBytes, first.currentAllocatedBytes, first.pairs });
                Console.WriteLine($"First typing on fresh snapshot / {prefixes.Length} keys / {count} bookmarks / {phrase}: {first}");
            }
            foreach (string query in new[] { "no-such-local-entry", "bookmark " + (count - 1) })
            {
                Equivalent(query, bookmarks);
                Func<IReadOnlyList<BrowserAddressSuggestion>> before = () => Legacy(query, original, history);
                Func<IReadOnlyList<BrowserAddressSuggestion>> after = () => Current(query, snapshot, history);
                var result = Measure(before, after);
                measurements.Add(new { bookmarks = count, query, result.samples, result.baselineMedianMs,
                    result.currentMedianMs, result.baselineP95Ms, result.currentP95Ms, result.baselineAllocatedBytes, result.currentAllocatedBytes, result.pairs });
                Console.WriteLine($"{count,6} bookmarks / {query}: {result}");
            }
        }
        var report = new {
            utc = DateTimeOffset.UtcNow, runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            scope = "Synthetic CPU/allocation microbenchmark of local suggestions and bookmark filtering, excluding XAML and WebView.",
            baselineBookmarkCollection = args[1], checkedQueries, checkedAddressPairs = checkedPairs, measurements, typing, firstTyping, flyout
        };
        File.WriteAllText(args[0], JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS: {checkedQueries} full suggestion equivalence cases; {checkedPairs} address identity pairs.");
    }

    private readonly record struct Sample(double milliseconds, long allocatedBytes);
    private readonly record struct Pair(int number, bool baselineFirst, Sample baseline, Sample candidate);

    private sealed record Measurement(int samples, double baselineMedianMs, double currentMedianMs,
        double baselineP95Ms, double currentP95Ms, long baselineAllocatedBytes, long currentAllocatedBytes, Pair[] pairs)
    {
        public override string ToString() =>
            $"median {baselineMedianMs:F4} -> {currentMedianMs:F4} ms, p95 {baselineP95Ms:F4} -> {currentP95Ms:F4} ms, allocated {baselineAllocatedBytes:N0} -> {currentAllocatedBytes:N0} bytes";
    }

    private static Measurement Measure<T>(Func<T> before, Func<T> after) => MeasurePrepared(() => before, () => after);

    private static Measurement MeasurePrepared<T>(Func<Func<T>> prepareBefore, Func<Func<T>> prepareAfter)
    {
        for (int warm = 0; warm < 12; warm++) { prepareBefore()(); prepareAfter()(); }
        var pairs = new Pair[31];
        for (int i = 0; i < pairs.Length; i++)
        {
            bool baselineFirst = i % 2 == 0;
            Sample baseline, candidate;
            if (baselineFirst)
            {
                baseline = Run(prepareBefore());
                candidate = Run(prepareAfter());
            }
            else
            {
                candidate = Run(prepareAfter());
                baseline = Run(prepareBefore());
            }
            pairs[i] = new Pair(i + 1, baselineFirst, baseline, candidate);
        }
        var oldTimes = pairs.Select(pair => pair.baseline.milliseconds).Order().ToArray();
        var newTimes = pairs.Select(pair => pair.candidate.milliseconds).Order().ToArray();
        return new(pairs.Length, oldTimes[15], newTimes[15], oldTimes[29], newTimes[29],
            pairs.Sum(pair => pair.baseline.allocatedBytes) / pairs.Length,
            pairs.Sum(pair => pair.candidate.allocatedBytes) / pairs.Length, pairs);
    }

    private static Sample Run<T>(Func<T> action)
    {
        long allocation = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        var result = action();
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocation;
        GC.KeepAlive(result);
        return new(elapsed, bytes);
    }
}

namespace StealthWorkspace.Services
{
    public class BookmarkItem
    {
        public string Title { get; set; } = "";
        public string Url { get; set; } = "";
    }
}
namespace StealthWorkspace.Models
{
    public class HistorySessionItem
    {
        public string Title { get; set; } = "";
        public string Url { get; set; } = "";
    }
}
'@
[IO.File]::WriteAllText((Join-Path $output 'Program.cs'), $program, $utf8)
$result = Join-Path $output 'results.json'
& dotnet run --project (Join-Path $output 'Performance.csproj') -c Release -- $result $baselineStorage |
    Tee-Object -FilePath (Join-Path $output 'results.txt')
if ($LASTEXITCODE -ne 0) { throw "Browser performance harness failed: $LASTEXITCODE" }
if ($Competition) {
    # Apply time budgets to a whole sequence of keystrokes. Absolute headroom
    # keeps sub-millisecond timer noise from dominating the relative comparison.
    $measurements = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
    $checks = foreach ($row in $measurements.typing) {
        $tailLimit = if ($row.bookmarks -le 10000) { 2.0 } else { 4.0 }
        $medianLimit = $row.baselineMedianMs * 1.05 + 0.02
        [pscustomobject]@{ Bookmarks=$row.bookmarks; Keys=$row.keys; Phrase=$row.phrase;
            P50Ms=$row.currentMedianMs; P50LimitMs=$medianLimit; P95Ms=$row.currentP95Ms; P95LimitMs=$tailLimit;
            Bytes=$row.currentAllocatedBytes; BaselineBytes=$row.baselineAllocatedBytes;
            Passed=($row.currentMedianMs -le $medianLimit -and $row.currentP95Ms -le $tailLimit -and
                $row.currentAllocatedBytes -le $row.baselineAllocatedBytes) }
    }
    $checks | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'competition.json') -Encoding UTF8
    foreach ($size in 200,10000,50000) {
        $phrases = @('technical report 2026', "bookmark $($size-1)", "collection/$($size-1)?item=image")
        foreach ($phase in 'typing','firstTyping') {
            $rows = @($measurements.$phase | Where-Object bookmarks -eq $size)
            if ($rows.Count -ne $phrases.Count -or (Compare-Object $phrases $rows.phrase) -or
                @($rows | Where-Object { $_.samples -ne 31 -or $_.pairs.Count -ne 31 }).Count) {
                throw "Incomplete paired address results for $size bookmarks in $phase."
            }
        }
    }
    if (@($checks | Where-Object { !$_.Passed }).Count) {
        throw "Address input exceeded its competition budget. Inspect $output/competition.json."
    }
}
Write-Output "Results: $result"
