// check-version-stamps.cs — verify that every version/size "stamp"
// recorded in the repo agrees with its source of truth.
//
// The full stamp set is listed in docs/RELEASING.md ("Version stamp
// set"). When you bump a version or rebuild a module, update the
// whole set, then run this script. Exit 0 = all stamps agree;
// exit 1 = at least one mismatch (each mismatch is printed).
//
// Sources of truth:
//   Wasmtime version : src/UsdWasmSharp/UsdWasmSharp.csproj
//                      (Wasmtime PackageReference)
//   Library version  : same csproj, <Version>
//   Target frameworks: same csproj, <TargetFrameworks>
//   Module size/hash : native/usd_fullapi.wasm and
//                      native/usd_imaging.wasm themselves (plus the
//                      committed *.wasm.sha256 files). Size checks
//                      are skipped when a module file is absent
//                      (fresh clone). Brotli sizes are computed with
//                      the BCL Brotli encoder at quality 11 (byte-size
//                      identical to the brotli CLI / python3-brotli
//                      the shell version fell back to).
//
// NOT stamps (excluded on purpose): dated build records in
// BUILDING.md (baseline / SIMD build entries with their own hashes),
// the 0.1.0 example figures in docs/RELEASING.md's release steps,
// and samples-godot/README.md's historical note that Wasmtime
// 50.0.1 aborted on Android (a fact about that version, not a pin).
//
// File-based C# program: run with `dotnet run scripts/check-version-stamps.cs`
// (no project file, no build step). Replaces check-version-stamps.sh.
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

string ScriptDir([CallerFilePath] string p = "") => Path.GetDirectoryName(p)!;
Directory.SetCurrentDirectory(Path.GetFullPath(Path.Combine(ScriptDir(), "..")));

int fail = 0;
void Mismatch(string msg) { Console.WriteLine($"MISMATCH: {msg}"); fail = 1; }
void Ok(string msg) => Console.WriteLine($"ok: {msg}");
static string FirstGroup(string text, string pattern)
{
    var m = Regex.Match(text, pattern);
    return m.Success ? m.Groups[1].Value : "";
}
static string ReadOrEmpty(string path) => File.Exists(path) ? File.ReadAllText(path) : "";

const string CoreProj = "src/UsdWasmSharp/UsdWasmSharp.csproj";
const string ImagingProj = "src/UsdWasmSharp.Imaging/UsdWasmSharp.Imaging.csproj";
const string WasmtimeRefPattern = @"PackageReference Include=""Wasmtime"" Version=""([^""]+)";

string coreText = ReadOrEmpty(CoreProj);
string wasmtimeVer = FirstGroup(coreText, WasmtimeRefPattern);
string libVer = FirstGroup(coreText, @"<Version>([^<]+)");
string tfms = FirstGroup(coreText, @"<TargetFrameworks>([^<]+)");
// net8.0;net10.0 -> "8.0 / 10.0"
string dotnetFmt = tfms.Replace("net", "").Replace(";", " / ");

if (wasmtimeVer == "" || libVer == "" || tfms == "")
{
    Console.Error.WriteLine($"FATAL: could not parse {CoreProj}");
    return 2;
}
Console.WriteLine($"sources of truth: Wasmtime {wasmtimeVer}, library {libVer}, .NET {dotnetFmt}");

// --- Wasmtime pin: the second csproj and CI must agree -------------
string imgVer = FirstGroup(ReadOrEmpty(ImagingProj), WasmtimeRefPattern);
if (imgVer == wasmtimeVer)
    Ok($"Imaging csproj Wasmtime == {wasmtimeVer}");
else
    Mismatch($"{ImagingProj} pins Wasmtime {imgVer}, core pins {wasmtimeVer}");

string ciText = ReadOrEmpty(".github/workflows/ci.yml");
string ciVer = FirstGroup(ciText, @"WASMTIME_VERSION:\s*""([^""]+)");
if (ciVer == wasmtimeVer)
    Ok($"ci.yml WASMTIME_VERSION == {wasmtimeVer}");
else
    Mismatch($".github/workflows/ci.yml WASMTIME_VERSION is {ciVer}, expected {wasmtimeVer}");

// --- Wasmtime version as written in prose/docs ----------------------
// The first version number following the word "Wasmtime" (within 40
// chars) on any line must be the pinned one. (Proximity matters: a
// line may also carry the OpenUSD version.) Lines about the
// standalone Wasmtime CLI (a separate spike tool, not the NuGet pin)
// are excluded.
var proseRe = new Regex(@"wasmtime[^0-9]{0,40}?([0-9]+\.[0-9]+\.[0-9]+)", RegexOptions.IgnoreCase);
foreach (var f in new[] { "README.md", "BUILDING.md", "docs/RELEASING.md",
                          "docs/third-party-inventory.md", ".github/workflows/ci.yml" })
{
    var found = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var line in File.ReadAllLines(f))
    {
        if (!line.Contains("wasmtime", StringComparison.OrdinalIgnoreCase)) continue;
        if (line.Contains("CLI")) continue;
        foreach (Match m in proseRe.Matches(line))
            found.Add(m.Groups[1].Value);
    }
    foreach (var v in found)
    {
        if (v != wasmtimeVer)
            Mismatch($"{f} mentions Wasmtime {v} (pinned: {wasmtimeVer})");
    }
}
Ok("prose Wasmtime mentions checked");

// The RELEASING correspondence row does not name Wasmtime on the row
// itself (it is in the header), so check its cell directly.
string[] releasingLines = File.ReadAllLines("docs/RELEASING.md");
var rowLines = releasingLines.Where(l => l.StartsWith($"| {libVer} |")).ToList();
if (rowLines.Any(l => l.Contains(wasmtimeVer)))
    Ok($"RELEASING correspondence row lists Wasmtime {wasmtimeVer}");
else
    Mismatch($"docs/RELEASING.md correspondence row lacks Wasmtime {wasmtimeVer}");

// NOTICE keeps the version on the line after "Wasmtime NuGet".
var versionRe = new Regex(@"[0-9]+\.[0-9]+\.[0-9]+");
string noticeVer = "";
string[] noticeLines = File.ReadAllLines("NOTICE");
for (int i = 0; i < noticeLines.Length && noticeVer == ""; i++)
{
    if (!noticeLines[i].Contains("Wasmtime NuGet")) continue;
    var m = versionRe.Match(noticeLines[i]);
    if (!m.Success && i + 1 < noticeLines.Length) m = versionRe.Match(noticeLines[i + 1]);
    if (m.Success) noticeVer = m.Value;
}
if (noticeVer == wasmtimeVer)
    Ok($"NOTICE Wasmtime == {wasmtimeVer}");
else
    Mismatch($"NOTICE says Wasmtime {noticeVer}, expected {wasmtimeVer}");

// --- Library version: fetch-script defaults and tables --------------
foreach (var f in new[] { "scripts/fetch-module.sh", "scripts/fetch-module.ps1",
                          "scripts/fetch-imaging-module.sh", "scripts/fetch-imaging-module.ps1" })
{
    if (File.ReadAllText(f).Contains($"v{libVer}"))
        Ok($"{f} defaults to v{libVer}");
    else
        Mismatch($"{f} does not default to v{libVer}");
}
if (File.ReadAllText("README.md").Contains($"| UsdWasmSharp | {libVer}"))
    Ok($"README version table == {libVer}");
else
    Mismatch($"README version table does not list UsdWasmSharp {libVer}");
if (rowLines.Count > 0)
    Ok($"RELEASING correspondence row == {libVer}");
else
    Mismatch($"docs/RELEASING.md has no correspondence row for {libVer}");

// --- .NET frameworks: RELEASING row must mirror the csproj ----------
if (rowLines.Any(l => l.Contains(dotnetFmt)))
    Ok($"RELEASING .NET column == {dotnetFmt}");
else
    Mismatch($"docs/RELEASING.md correspondence row lacks .NET {dotnetFmt}");

// --- Module sizes / hashes ------------------------------------------
static string StripCommas(string path) => File.ReadAllText(path).Replace(",", "");

long BrotliSize(byte[] data)
{
    byte[] dest = new byte[BrotliEncoder.GetMaxCompressedLength(data.Length)];
    using var enc = new BrotliEncoder(11, 22);
    var status = enc.Compress(data, dest, out _, out int written, true);
    if (status != System.Buffers.OperationStatus.Done)
        throw new InvalidOperationException($"brotli compression failed: {status}");
    return written;
}

void CheckModule(string wasm, string name)
{
    if (!File.Exists(wasm))
    {
        Console.WriteLine($"skip: {wasm} not present (size/hash checks for {name} skipped)");
        return;
    }
    byte[] bytes = File.ReadAllBytes(wasm);
    long size = bytes.LongLength;
    string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    string recorded = File.ReadAllText(wasm + ".sha256").Split(' ')[0].Trim();
    if (hash == recorded)
        Ok($"{name} sha256 matches {wasm}.sha256");
    else
        Mismatch($"{name} sha256 is {hash}, {wasm}.sha256 records {recorded}");

    string readme = StripCommas("README.md");
    if (readme.Contains($"{size} bytes"))
        Ok($"README lists {name} size {size}");
    else
        Mismatch($"README does not list {name} size {size} bytes");
    if (name == "imaging module")
    {
        if (StripCommas("BUILDING.md").Contains($"{size} bytes"))
            Ok($"BUILDING lists imaging size {size}");
        else
            Mismatch($"BUILDING does not list imaging size {size} bytes");
    }

    // Brotli-11 size (BCL encoder; always available, unlike the shell
    // version's CLI/python fallback).
    if (name == "imaging module")
    {
        long br = BrotliSize(bytes);
        if (readme.Contains($"{br} bytes"))
            Ok($"README lists imaging brotli {br}");
        else
            Mismatch($"README does not list imaging brotli size {br} bytes");
        if (StripCommas("BUILDING.md").Contains($"{br} bytes"))
            Ok($"BUILDING lists imaging brotli {br}");
        else
            Mismatch($"BUILDING does not list imaging brotli size {br} bytes");
    }
}

CheckModule("native/usd_fullapi.wasm", "core module");
CheckModule("native/usd_imaging.wasm", "imaging module");

if (fail != 0)
{
    Console.WriteLine("version stamp check FAILED — see docs/RELEASING.md \"Version stamp set\"");
    return 1;
}
Console.WriteLine("all version stamps agree");
return 0;
