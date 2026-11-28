param(
    [Parameter(Mandatory)][string]$BaselineAssembly,
    [Parameter(Mandatory)][string]$CandidateAssembly,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(5,100)][int]$Pairs = 20
)
$ErrorActionPreference = 'Stop'
$before = (Resolve-Path -LiteralPath $BaselineAssembly).Path
$after = (Resolve-Path -LiteralPath $CandidateAssembly).Path
$root = [IO.Path]::GetFullPath($OutputDirectory)
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path.TrimEnd('\') + '\'
if ($root.StartsWith($repo, [StringComparison]::OrdinalIgnoreCase) -and
    !$root.StartsWith($repo + 'artifacts\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Inside the project, keep generated benchmark code under artifacts.'
}
if (Test-Path -LiteralPath $root) { throw 'Choose a new measurement directory.' }
$null = New-Item -ItemType Directory -Path $root
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows10.0.26100.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $root 'Probe.csproj') -Encoding utf8
@"
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

var root = args[2];
int pairs = int.Parse(args[3]);
var samples = new List<object>();
var fixtures = new List<object>();
byte[] key = RandomNumberGenerator.GetBytes(32);
// Activate the same native Windows App SDK that the app uses for its module initializer.
NativeLibrary.Load(Path.Combine(Path.GetDirectoryName(args[0])!, "Microsoft.WindowsAppRuntime.dll"));
var builds = new[] { Load("baseline", args[0]), Load("candidate", args[1]) };
var report = new {
    architecture = RuntimeInformation.ProcessArchitecture.ToString(), os = RuntimeInformation.OSDescription,
    runtime = RuntimeInformation.FrameworkDescription, logicalProcessors = Environment.ProcessorCount,
    timerFrequency = Stopwatch.Frequency, pairs, methodology = "Warm filesystem; production synchronous DecryptToFile including durable output flush. Alternating AB/BA order; two discarded pairs for each size. SHA-256 verified after every sample outside timer. Allocation is managed bytes on the calling thread, not process RSS.",
    baselineAssembly = args[0], baselineSha256 = Hash(args[0]), candidateAssembly = args[1], candidateSha256 = Hash(args[1]),
    fixtures, samples
};
foreach (int size in new[] { 0, 16384, 524288, 1048593 })
{
    string plain = Path.Combine(root, size + ".bin");
    string encrypted = Path.Combine(root, size + ".vault");
    byte[] data = new byte[size];
    new Random(20319 + size).NextBytes(data);
    File.WriteAllBytes(plain, data);
    builds[0].encrypt(plain, encrypted, key, null, default);
    string expected = Hash(plain);
    // Verify both implementations still reject an authenticated record with the wrong ciphertext.
    if (size > 0) {
        byte[] corrupt = File.ReadAllBytes(encrypted);
        corrupt[^1] ^= 1;
        string bad = Path.Combine(root, size + "-altered.vault");
        File.WriteAllBytes(bad, corrupt);
        foreach (var build in builds) {
            bool rejected = false;
            try { build.decrypt(bad, Path.Combine(root, build.name + "-altered.out"), key, null, default); }
            catch (CryptographicException) { rejected = true; }
            if (!rejected) throw new InvalidDataException("Tampered ciphertext was accepted.");
        }
    }
    fixtures.Add(new { size, sha256 = expected, tamperRejectionChecked = size > 0 });
    for (int pair = -2; pair < pairs; pair++)
    {
        for (int slot = 0; slot < 2; slot++)
        {
            var build = builds[(slot + (pair & 1)) % 2];
            string output = Path.Combine(root, build.name + ".out");
            long start = Stopwatch.GetTimestamp();
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            build.decrypt(encrypted, output, key, null, default);
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (Hash(output) != expected) throw new InvalidDataException("Decrypted bytes differ.");
            if (pair >= 0) samples.Add(new { size, pair, slot, build = build.name, elapsedMs = elapsed, allocatedBytes = allocated });
        }
    }
}
CryptographicOperations.ZeroMemory(key);
File.WriteAllText(Path.Combine(root, "samples.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

static string Hash(string path) {
    using var file = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(file));
}
static (string name, Transform encrypt, Transform decrypt) Load(string name, string file) {
    var context = new AssemblyLoadContext(name);
    context.Resolving += (_, dependency) => {
        string path = Path.Combine(Path.GetDirectoryName(file)!, dependency.Name + ".dll");
        return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
    };
    var type = context.LoadFromAssemblyPath(file).GetType("StealthWorkspace.Services.CryptoService", true)!;
    return (name, type.GetMethod("EncryptFile")!.CreateDelegate<Transform>(), type.GetMethod("DecryptToFile")!.CreateDelegate<Transform>());
}
delegate void Transform(string src, string dst, byte[] key, IProgress<double> progress, CancellationToken token);
"@ | Set-Content -LiteralPath (Join-Path $root 'Program.cs') -Encoding utf8
$priorPath = $env:PATH
try {
    $env:PATH = (Split-Path -Parent $before) + ';' + (Split-Path -Parent $after) + ';' + $priorPath
    dotnet run -c Release --project (Join-Path $root 'Probe.csproj') -- $before $after $root $Pairs
} finally { $env:PATH = $priorPath }
if ($LASTEXITCODE -ne 0) { throw 'Vault export measurements or integrity verification failed.' }
$report = Get-Content -Raw -LiteralPath (Join-Path $root 'samples.json') | ConvertFrom-Json
$summary = foreach ($group in ($report.samples | Group-Object size,build)) {
    $times = @($group.Group.elapsedMs | Sort-Object)
    $allocations = @($group.Group.allocatedBytes | Sort-Object)
    $middle = [int][math]::Ceiling($times.Count / 2) - 1
    [pscustomobject]@{ Bytes=$group.Group[0].size; Build=$group.Group[0].build; Samples=$times.Count;
        P50Ms=$times[$middle]; P95Ms=$times[[int][math]::Ceiling($times.Count * .95)-1]; P50AllocatedBytes=$allocations[$middle] }
}
$summary | Export-Csv -NoTypeInformation -Encoding utf8 -LiteralPath (Join-Path $root 'summary.csv')
$summary | Format-Table
