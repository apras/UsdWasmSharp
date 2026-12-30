// Fetch pinned open-source USD test assets into a cache outside the repo.
//
// Assets are declared in assets.json (next to this script).  Nothing is ever
// written into the test tree: downloads and extracted files live in the cache
// directory (default ~/.cache/usdwasmsharp-test-assets, override with
// --cache-dir or the USDWASM_TEST_ASSET_CACHE environment variable).
//
// Two entry kinds are supported:
//
//   archive  One pinned archive (e.g. a GitHub codeload tarball at a pinned
//            commit).  Verified against the recorded sha256, extracted with a
//            path-traversal guard.  "stripComponents" drops leading path
//            components (codeload tarballs wrap everything in <repo>-<sha>/).
//   files    An explicit file list fetched from a pinned raw-file base URL
//            (used for single assets inside a large repository, where the
//            whole-repo tarball would be hundreds of MB).  Each file is
//            verified against its own recorded sha256.
//
// Entries marked "restricted": true are NOT open source (e.g. Pixar sample
// assets under the USD Asset EULA: personal, non-commercial testing only, no
// distribution).  They are skipped unless --include-restricted is passed.
// The default asset set contains no restricted entries; see notes in
// assets.json.
//
// On success a resolved manifest is written to <cache>/resolved.json:
//   [{"id": ..., "rootPath": <absolute path>, "license": ..., "source": ...}]
// which asset_oracle.py (and the C# test runner) consume.
//
// BCL only.  Idempotent: present files/archives with matching sha256 are
// not re-downloaded unless --force is given.  A sha256 mismatch is a hard
// failure (the partial download is deleted).
//
// Note on GitHub codeload tarballs: the sha256 pins the exact bytes GitHub
// served when the entry was recorded.  GitHub does not guarantee tarball
// bytes are stable forever; if a hash mismatch ever appears for an archive
// entry, re-verify the pinned commit contents before updating the hash.
//
// File-based C# port of fetch_assets.py (`dotnet run fetch_assets.cs ...`);
// behaviour and output are identical to the Python original.

using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
string defaultCache = Path.Combine(home, ".cache", "usdwasmsharp-test-assets");
string scriptDir = Path.GetDirectoryName(ScriptPath())!;

string assetsPath = Path.Combine(scriptDir, "assets.json");
string cacheDirArg =
    Environment.GetEnvironmentVariable("USDWASM_TEST_ASSET_CACHE") is { Length: > 0 } env
        ? env : defaultCache;
bool listOnly = false, force = false, includeRestricted = false;
var only = new List<string>();

try
{
    for (int i = 0; i < args.Length; i++)
    {
        string a = args[i];
        string? value = null;
        int eq = a.IndexOf('=');
        if (a.StartsWith("--") && eq > 2)
        {
            value = a[(eq + 1)..];
            a = a[..eq];
        }
        string Next()
        {
            if (value != null) return value;
            if (i + 1 >= args.Length)
                throw new HardFail($"fetch_assets.cs: error: argument {a}: expected one argument");
            return args[++i];
        }
        switch (a)
        {
            case "--assets": assetsPath = Next(); break;
            case "--cache-dir": cacheDirArg = Next(); break;
            case "--list": listOnly = true; break;
            case "--force": force = true; break;
            case "--include-restricted": includeRestricted = true; break;
            case "--only": only.Add(Next()); break;
            case "--help":
            case "-h":
                Console.WriteLine("usage: fetch_assets.cs [--assets ASSETS] [--cache-dir CACHE_DIR] [--list]");
                Console.WriteLine("                       [--force] [--include-restricted] [--only ID]");
                Console.WriteLine();
                Console.WriteLine("Fetch pinned open-source USD test assets into a cache outside the repo.");
                return 0;
            default:
                Console.Error.WriteLine($"fetch_assets.cs: error: unrecognized argument: {args[i]}");
                return 2;
        }
    }
    return Run();
}
catch (HardFail ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

int Run()
{
    using var declDoc = JsonDocument.Parse(File.ReadAllText(assetsPath));
    JsonElement decl = declDoc.RootElement;
    var entries = new List<JsonElement>();
    foreach (JsonElement e in decl.GetProperty("assets").EnumerateArray())
        entries.Add(e.Clone());
    string cacheDir = Fetch.ResolvePath(Fetch.ExpandUser(cacheDirArg));

    var selected = new List<JsonElement>();
    foreach (JsonElement entry in entries)
    {
        string id = entry.GetProperty("id").GetString()!;
        if (only.Count > 0 && !only.Contains(id))
            continue;
        if (entry.TryGetProperty("restricted", out JsonElement r) &&
            r.ValueKind == JsonValueKind.True && !includeRestricted)
        {
            Console.WriteLine($"SKIP {id}: restricted license " +
                $"({entry.GetProperty("license").GetString()}); pass " +
                "--include-restricted to fetch it for personal testing only");
            continue;
        }
        selected.Add(entry);
    }
    if (only.Count > 0)
    {
        var known = new HashSet<string>(entries.Select(
            e => e.GetProperty("id").GetString()!));
        var unknown = only.Where(id => !known.Contains(id))
                          .Distinct().OrderBy(id => id, StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
            throw new HardFail("ERROR: unknown asset id(s): [" +
                string.Join(", ", unknown.Select(Fetch.PyStrRepr)) + "]");
    }

    long total = selected.Sum(Fetch.AssetTotalSize);
    Console.WriteLine($"{selected.Count} asset(s), total download " +
        $"{Fetch.Human(total)} ({total} bytes), cache: {cacheDir}");
    foreach (JsonElement entry in selected)
    {
        Console.WriteLine($"- {entry.GetProperty("id").GetString()}: " +
            $"{Fetch.Human(Fetch.AssetTotalSize(entry))}, " +
            $"license {entry.GetProperty("license").GetString()}, " +
            $"source {entry.GetProperty("source").GetString()}");
        if (entry.TryGetProperty("restricted", out JsonElement r) &&
            r.ValueKind == JsonValueKind.True)
            Console.WriteLine("  WARNING: restricted license — NOT open source. " +
                "Personal non-commercial testing only; do not " +
                "redistribute or commit these files.");
    }
    if (listOnly)
        return 0;

    Directory.CreateDirectory(cacheDir);
    var resolved = new List<(string Id, string RootPath, string License, string Source)>();
    foreach (JsonElement entry in selected)
    {
        string id = entry.GetProperty("id").GetString()!;
        Console.WriteLine($"[{id}] {Fetch.Human(Fetch.AssetTotalSize(entry))}, " +
            $"{entry.GetProperty("license").GetString()}, " +
            $"{entry.GetProperty("source").GetString()}");
        string kind = entry.GetProperty("kind").GetString()!;
        string dest = kind switch
        {
            "archive" => Fetch.FetchArchiveEntry(entry, cacheDir, force),
            "files" => Fetch.FetchFilesEntry(entry, cacheDir, force),
            _ => throw new HardFail(
                $"ERROR: unknown kind {Fetch.PyStrRepr(kind)} for {id}"),
        };
        string root = Fetch.ResolvePath(Path.Combine(
            dest, entry.GetProperty("rootSubpath").GetString()!
                .Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(root))
            throw new HardFail($"ERROR: root file missing after fetch: {root}");
        Console.WriteLine($"  root: {root}");
        resolved.Add((id, root,
            entry.GetProperty("license").GetString()!,
            entry.GetProperty("source").GetString()!));
    }

    string manifest = Path.Combine(cacheDir, "resolved.json");
    File.WriteAllText(manifest, Fetch.WriteResolvedJson(resolved) + "\n");
    Console.WriteLine($"wrote {manifest} ({resolved.Count} asset(s))");
    return 0;
}

static string ScriptPath([CallerFilePath] string p = "") => p;

sealed class HardFail(string message) : Exception(message);

static class Fetch
{
    const string UserAgent = "UsdWasmSharp-test-asset-fetch/1.0";

    static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.None,
        AllowAutoRedirect = true,
    });

    public static string ExpandUser(string path)
    {
        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/") || path.StartsWith("~\\"))
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                path[2..]);
        return path;
    }

    /// <summary>Path.resolve(): absolute, normalized, symlinks resolved
    /// for the deepest existing component.</summary>
    public static string ResolvePath(string path)
    {
        string full = Path.GetFullPath(path);
        if (File.Exists(full) || Directory.Exists(full))
        {
            FileSystemInfo info = File.Exists(full)
                ? new FileInfo(full) : new DirectoryInfo(full);
            string? target = info.ResolveLinkTarget(true)?.FullName;
            return target ?? full;
        }
        string? parent = Path.GetDirectoryName(full);
        if (parent == null || parent == full) return full;
        return Path.Combine(ResolvePath(parent), Path.GetFileName(full));
    }

    public static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1 << 20];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            inc.AppendData(buffer, 0, read);
        return Convert.ToHexString(inc.GetHashAndReset()).ToLowerInvariant();
    }

    public static string Human(long n)
    {
        double v = n;
        foreach (string unit in new[] { "B", "KiB", "MiB", "GiB" })
        {
            if (v < 1024 || unit == "GiB")
                return unit != "B"
                    ? v.ToString("F1", CultureInfo.InvariantCulture) + " " + unit
                    : $"{n} B";
            v /= 1024.0;
        }
        throw new InvalidOperationException();
    }

    public static string PyStrRepr(string s)
    {
        char quote = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder();
        sb.Append(quote);
        foreach (char c in s)
        {
            if (c == '\\') sb.Append("\\\\");
            else if (c == quote) sb.Append('\\').Append(c);
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (char.IsControl(c))
                sb.Append(c <= 0xff ? $"\\x{(int)c:x2}" : $"\\u{(int)c:x4}");
            else sb.Append(c);
        }
        return sb.Append(quote).ToString();
    }

    static string WithJsonWriter(Action<Utf8JsonWriter> body)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            body(writer);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>json.dumps(want, indent=2) for the extraction marker.</summary>
    public static string WriteMarkerJson(string sha256, int stripComponents) =>
        WithJsonWriter(w =>
        {
            w.WriteStartObject();
            w.WriteString("kind", "archive");
            w.WriteString("sha256", sha256);
            w.WriteNumber("stripComponents", stripComponents);
            w.WriteEndObject();
        });

    /// <summary>json.dumps(resolved, indent=2) for the resolved manifest.</summary>
    public static string WriteResolvedJson(
        List<(string Id, string RootPath, string License, string Source)> items) =>
        WithJsonWriter(w =>
        {
            w.WriteStartArray();
            foreach (var (id, rootPath, license, source) in items)
            {
                w.WriteStartObject();
                w.WriteString("id", id);
                w.WriteString("rootPath", rootPath);
                w.WriteString("license", license);
                w.WriteString("source", source);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });

    /// <summary>Download url to dest (atomically), verifying sha256.
    /// Hard-fail.</summary>
    public static long Download(string url, string dest, string expectedSha256,
                                long? expectedSize = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        string tmp = Path.Combine(Path.GetDirectoryName(dest)!,
                                  "tmp" + Path.GetRandomFileName() + ".part");
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            using (var resp = Http.Send(req, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                using var src = resp.Content.ReadAsStream();
                using var outStream = File.Create(tmp);
                byte[] buffer = new byte[1 << 20];
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    outStream.Write(buffer, 0, read);
                    inc.AppendData(buffer, 0, read);
                    total += read;
                }
            }
            string digest = Convert.ToHexString(inc.GetHashAndReset()).ToLowerInvariant();
            if (digest != expectedSha256)
                throw new HardFail(
                    $"ERROR: sha256 mismatch for {url}\n" +
                    $"  expected {expectedSha256}\n" +
                    $"  actual   {digest}\n" +
                    "  (download discarded; if this is a GitHub codeload " +
                    "tarball, verify the pinned commit before updating " +
                    "assets.json)");
            if (expectedSize != null && total != expectedSize.Value)
                throw new HardFail(
                    $"ERROR: size mismatch for {url}: expected " +
                    $"{expectedSize}, got {total}");
            File.Move(tmp, dest, overwrite: true);
            return total;
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>Resolve an archive member name inside destRoot, or return
    /// null for entries that must be skipped (the stripped wrapper dir
    /// itself). Throws on absolute paths / traversal outside destRoot.</summary>
    public static string? SafeMemberPath(string destRoot, string memberName,
                                         int stripComponents)
    {
        var parts = memberName.Replace('\\', '/').Split('/')
            .Where(p => p != "" && p != ".").ToList();
        if (parts.Any(p => p == "..") || memberName.StartsWith("/"))
            throw new HardFail(
                $"ERROR: unsafe archive member path: {PyStrRepr(memberName)}");
        parts = parts.Skip(stripComponents).ToList();
        if (parts.Count == 0)
            return null;
        string target = destRoot;
        foreach (string p in parts)
            target = Path.Combine(target, p);
        string fullRoot = Path.GetFullPath(destRoot);
        string fullTarget = Path.GetFullPath(target);
        if (fullTarget != fullRoot &&
            !fullTarget.StartsWith(fullRoot + Path.DirectorySeparatorChar))
            throw new HardFail(
                $"ERROR: archive member escapes destination: {PyStrRepr(memberName)}");
        return target;
    }

    /// <summary>Extract tar(.gz/.xz/.bz2) or zip into destRoot (fresh
    /// directory). bzip2/xz-compressed tarballs are not supported by the
    /// BCL; the pinned asset set uses .tar.gz and .zip only.</summary>
    public static void ExtractArchive(string archivePath, string destRoot,
                                      int stripComponents)
    {
        Directory.CreateDirectory(destRoot);
        string name = Path.GetFileName(archivePath).ToLowerInvariant();
        if (name.EndsWith(".zip"))
        {
            using var zf = ZipFile.OpenRead(archivePath);
            foreach (ZipArchiveEntry info in zf.Entries)
            {
                string? target = SafeMemberPath(destRoot, info.FullName,
                                                stripComponents);
                if (target == null) continue;
                if (info.Name == "")
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                // Reject symlinks stored in zip entries.
                int mode = (info.ExternalAttributes >> 16) & 0xF000;
                if (mode == 0xA000)
                    throw new HardFail(
                        $"ERROR: symlink in archive: {PyStrRepr(info.FullName)}");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var src = info.Open();
                using var outStream = File.Create(target);
                src.CopyTo(outStream);
            }
            return;
        }
        using var raw = File.OpenRead(archivePath);
        Stream input = raw;
        byte[] magic = new byte[6];
        int got = raw.Read(magic, 0, magic.Length);
        raw.Position = 0;
        if (got >= 2 && magic[0] == 0x1f && magic[1] == 0x8b)
            input = new GZipStream(raw, CompressionMode.Decompress);
        else if (got >= 3 && magic[0] == (byte)'B' && magic[1] == (byte)'Z' &&
                 magic[2] == (byte)'h')
            throw new HardFail(
                $"ERROR: bzip2 tarballs are not supported: {archivePath}");
        else if (got >= 6 && magic[0] == 0xfd && magic[1] == (byte)'7' &&
                 magic[2] == (byte)'z' && magic[3] == (byte)'X' &&
                 magic[4] == (byte)'Z' && magic[5] == 0x00)
            throw new HardFail(
                $"ERROR: xz tarballs are not supported: {archivePath}");
        using var reader = new TarReader(input);
        TarEntry? member;
        while ((member = reader.GetNextEntry()) != null)
        {
            string? target = SafeMemberPath(destRoot, member.Name,
                                            stripComponents);
            if (target == null) continue;
            if (member.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(target);
            }
            else if (member.EntryType is TarEntryType.RegularFile or
                     TarEntryType.V7RegularFile or TarEntryType.ContiguousFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (member.DataStream == null)
                    throw new HardFail(
                        $"ERROR: cannot read archive member {PyStrRepr(member.Name)}");
                using var outStream = File.Create(target);
                member.DataStream.CopyTo(outStream);
            }
            else
            {
                // Symlinks/hardlinks/devices: never materialize them.
                throw new HardFail(
                    $"ERROR: non-regular archive member {PyStrRepr(member.Name)} " +
                    $"(type {TarTypeRepr(member.EntryType)})");
            }
        }
    }

    static string TarTypeRepr(TarEntryType type)
    {
        char c = type switch
        {
            TarEntryType.V7RegularFile => '\0',
            TarEntryType.RegularFile => '0',
            TarEntryType.HardLink => '1',
            TarEntryType.SymbolicLink => '2',
            TarEntryType.ContiguousFile => '7',
            TarEntryType.LongLink => 'K',
            TarEntryType.LongPath => 'L',
            TarEntryType.CharacterDevice => '3',
            TarEntryType.BlockDevice => '4',
            TarEntryType.Directory => '5',
            TarEntryType.Fifo => '6',
            TarEntryType.ExtendedAttributes => 'x',
            TarEntryType.GlobalExtendedAttributes => 'g',
            TarEntryType.DirectoryList => 'D',
            TarEntryType.MultiVolume => 'M',
            TarEntryType.RenamedOrSymlinked => 'N',
            TarEntryType.SparseFile => 'S',
            TarEntryType.TapeVolume => 'V',
            _ => '?',
        };
        return c == '\0' ? "b'\\x00'" : $"b'{c}'";
    }

    public static long AssetTotalSize(JsonElement entry)
    {
        if (entry.GetProperty("kind").GetString() == "archive")
            return entry.GetProperty("archive").GetProperty("sizeBytes").GetInt64();
        long sum = 0;
        foreach (JsonElement f in entry.GetProperty("files").EnumerateArray())
            sum += f.GetProperty("sizeBytes").GetInt64();
        return sum;
    }

    public static string FetchArchiveEntry(JsonElement entry, string cacheDir,
                                           bool force)
    {
        JsonElement arch = entry.GetProperty("archive");
        string sha = arch.GetProperty("sha256").GetString()!;
        string suffix = arch.TryGetProperty("filenameSuffix", out JsonElement sfx)
            ? sfx.GetString()! : ".tar.gz";
        int strip = arch.TryGetProperty("stripComponents", out JsonElement sc)
            ? sc.GetInt32() : 0;
        string cached = Path.Combine(cacheDir, "downloads", sha + suffix);
        if (force || !File.Exists(cached) || Sha256Of(cached) != sha)
        {
            Console.WriteLine($"  downloading {arch.GetProperty("url").GetString()}");
            Download(arch.GetProperty("url").GetString()!, cached, sha,
                     arch.GetProperty("sizeBytes").GetInt64());
        }
        else
        {
            Console.WriteLine($"  archive cached ({Human(new FileInfo(cached).Length)}, sha256 ok)");
        }

        string id = entry.GetProperty("id").GetString()!;
        string dest = Path.Combine(cacheDir, "assets", id);
        string marker = Path.Combine(cacheDir, "assets", id + ".fetch.json");
        if (!force && Directory.Exists(dest) && File.Exists(marker) &&
            MarkerMatches(marker, sha, strip))
        {
            Console.WriteLine("  already extracted");
            return dest;
        }
        string tmpDest = Path.Combine(cacheDir, "assets", id + ".tmp-extract");
        DeleteTree(tmpDest);
        ExtractArchive(cached, tmpDest, strip);
        DeleteTree(dest);
        Directory.Move(tmpDest, dest);
        File.WriteAllText(marker, WriteMarkerJson(sha, strip) + "\n");
        Console.WriteLine("  extracted");
        return dest;
    }

    static bool MarkerMatches(string markerPath, string sha, int strip)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(markerPath));
            JsonElement m = doc.RootElement;
            if (m.ValueKind != JsonValueKind.Object) return false;
            int count = 0;
            foreach (JsonProperty _ in m.EnumerateObject()) count++;
            if (count != 3) return false;
            return m.TryGetProperty("kind", out JsonElement k) &&
                   k.GetString() == "archive" &&
                   m.TryGetProperty("sha256", out JsonElement s) &&
                   s.GetString() == sha &&
                   m.TryGetProperty("stripComponents", out JsonElement sc) &&
                   sc.ValueKind == JsonValueKind.Number &&
                   sc.GetDouble() == strip;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string FetchFilesEntry(JsonElement entry, string cacheDir,
                                         bool force)
    {
        string dest = Path.Combine(cacheDir, "assets",
                                   entry.GetProperty("id").GetString()!);
        string baseUrl = entry.GetProperty("baseUrl").GetString()!;
        if (!baseUrl.EndsWith("/")) baseUrl += "/";
        int fetched = 0, skipped = 0;
        foreach (JsonElement f in entry.GetProperty("files").EnumerateArray())
        {
            string rel = f.GetProperty("path").GetString()!;
            if (rel.StartsWith("/") || rel.Split('/').Contains(".."))
                throw new HardFail(
                    $"ERROR: unsafe file path in assets.json: {PyStrRepr(rel)}");
            string target = Path.Combine(dest,
                rel.Replace('/', Path.DirectorySeparatorChar));
            if (!force && File.Exists(target) &&
                new FileInfo(target).Length == f.GetProperty("sizeBytes").GetInt64() &&
                Sha256Of(target) == f.GetProperty("sha256").GetString())
            {
                skipped++;
                continue;
            }
            Download(baseUrl + rel, target,
                     f.GetProperty("sha256").GetString()!,
                     f.GetProperty("sizeBytes").GetInt64());
            fetched++;
        }
        Console.WriteLine($"  files: {fetched} downloaded, {skipped} already present (sha256 ok)");
        return dest;
    }

    static void DeleteTree(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
    }
}
