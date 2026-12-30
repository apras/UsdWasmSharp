// Estimate how much of the generated UsdWasmSharp API the tests exercise.
//
// This is a *static, source-level estimator*, not a runtime coverage tool.
// It parses ``Generated.cs`` for the generated classes and their public
// method signatures, then scans C# test sources for class references and
// method calls, inferring receiver types where that is feasible with
// simple, documented heuristics.  A call is "mapped" when it can be
// attributed to a ``(class, methodName)`` pair that exists in the
// generated API.
//
// The headline number is the count of mapped ``(class, methodName)``
// pairs, reported against two denominators:
//
// * the number of unique ``(class, methodName)`` pairs in Generated.cs
//   (the like-for-like denominator), and
// * ``methods_generated`` from coverage.json (8,850 C++ methods), where
//   the mapped-pair count is only a lower-bound-ish estimate: overloads
//   collapse into one pair, so a pair may stand for several exercised
//   C++ methods, while unmapped/chained/helper-mediated calls are
//   missed entirely.  No scaling factor is applied -- inventing one
//   would be false precision.  See ``CAVEATS`` below / in the output.
//
// Constructors are reported separately and never counted as methods.
//
// Usage (defaults are relative to this script's location, so it works
// from any working directory):
//
//     dotnet run --file coverage.cs            # scan tests/ (this dir)
//     dotnet run --file coverage.cs --tests ../demo
//     dotnet run --file coverage.cs --out report.json
//
// BCL only, deterministic output (all lists sorted, no timestamps).
// Exit status is 0 whenever the estimate could be produced; this tool
// reports, it does not gate.
//
// File-based C# port of coverage.py; behaviour and output are identical
// to the Python original.

using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

string scriptDir = Path.GetDirectoryName(ScriptPath())!;
string generatedPath = scriptDir + "/../../src/UsdWasmSharp/Generated/Generated.cs";
string testsPath = scriptDir;
string coverageJsonPath = scriptDir + "/../../docs/coverage.json";
string? outPath = null;
int topN = 20;
bool jsonOnly = false;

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
        {
            Console.Error.WriteLine($"coverage.cs: error: argument {a}: expected one argument");
            Environment.Exit(2);
        }
        return args[++i];
    }
    switch (a)
    {
        case "--generated": generatedPath = Next(); break;
        case "--tests": testsPath = Next(); break;
        case "--coverage-json": coverageJsonPath = Next(); break;
        case "--out": outPath = Next(); break;
        case "--top":
            if (!int.TryParse(Next(), NumberStyles.Integer,
                              CultureInfo.InvariantCulture, out topN))
            {
                Console.Error.WriteLine("coverage.cs: error: argument --top: invalid int value");
                return 2;
            }
            break;
        case "--json-only": jsonOnly = true; break;
        case "--help":
        case "-h":
            Console.WriteLine("usage: coverage.cs [--generated GENERATED] [--tests TESTS]");
            Console.WriteLine("                   [--coverage-json COVERAGE_JSON] [--out OUT]");
            Console.WriteLine("                   [--top TOP] [--json-only]");
            return 0;
        default:
            Console.Error.WriteLine($"coverage.cs: error: unrecognized argument: {args[i]}");
            return 2;
    }
}

if (!File.Exists(generatedPath))
{
    Console.Error.WriteLine($"error: generated file not found: {generatedPath}");
    return 2;
}
if (!File.Exists(testsPath) && !Directory.Exists(testsPath))
{
    Console.Error.WriteLine($"error: tests path not found: {testsPath}");
    return 2;
}

GeneratedApi api = CoverageTool.ParseGenerated(generatedPath);
JsonElement? coverageJson = null;
if (File.Exists(coverageJsonPath))
{
    using var doc = JsonDocument.Parse(
        File.ReadAllText(coverageJsonPath, Encoding.UTF8));
    coverageJson = doc.RootElement.Clone();
}
else
{
    Console.Error.WriteLine(
        $"note: coverage.json not found at {coverageJsonPath}; " +
        "C++ totals unavailable");
}

var scanner = new TestScanner(api);
var scans = new List<FileScan>();
foreach (string path in CoverageTool.CollectTestFiles(testsPath))
{
    string label = Directory.Exists(testsPath)
        ? Path.GetRelativePath(testsPath, path)
        : Path.GetFileName(path);
    scans.Add(scanner.Scan(label, File.ReadAllText(path, Encoding.UTF8)));
}

var inputs = new ReportInputs(
    generatedPath, testsPath, coverageJson.HasValue ? coverageJsonPath : null);
ReportData report = CoverageTool.BuildReport(
    api, scans, coverageJson, inputs, Math.Max(topN, 0));
string jsonText = PyJson.Dump(report.ToJsonModel()) + "\n";

if (outPath != null)
    File.WriteAllText(outPath, jsonText, new UTF8Encoding(false));
if (jsonOnly)
{
    Console.Out.Write(jsonText);
}
else
{
    Console.Out.Write(CoverageTool.HumanSummary(report));
    Console.Out.Write("\n");
    Console.Out.Write("\n--- JSON ---\n");
    Console.Out.Write(jsonText);
}
return 0;

static string ScriptPath([CallerFilePath] string p = "") => p;

// ---------------------------------------------------------------------------
// Small ordered JSON model + Python-compatible dumps(indent=2).
// ---------------------------------------------------------------------------

/// <summary>An insertion-ordered JSON object.</summary>
sealed class JObj : List<KeyValuePair<string, object?>>
{
    public void Add(string key, object? value) =>
        Add(new KeyValuePair<string, object?>(key, value));
}

/// <summary>A JSON array.</summary>
sealed class JArr : List<object?>
{
    public JArr() { }
    public JArr(IEnumerable<object?> items) : base(items) { }
}

static class PyJson
{
    public static string Dump(object? value)
    {
        var sb = new StringBuilder();
        Write(sb, value, 0);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, object? value, int level)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case int i:
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
                break;
            case long l:
                sb.Append(l.ToString(CultureInfo.InvariantCulture));
                break;
            case double d:
                sb.Append(PyFloat.Repr(d));
                break;
            case string s:
                WriteString(sb, s);
                break;
            case JObj obj:
            {
                if (obj.Count == 0) { sb.Append("{}"); break; }
                sb.Append("{\n");
                for (int i = 0; i < obj.Count; i++)
                {
                    if (i > 0) sb.Append(",\n");
                    sb.Append(' ', (level + 1) * 2);
                    WriteString(sb, obj[i].Key);
                    sb.Append(": ");
                    Write(sb, obj[i].Value, level + 1);
                }
                sb.Append('\n').Append(' ', level * 2).Append('}');
                break;
            }
            case JArr arr:
            {
                if (arr.Count == 0) { sb.Append("[]"); break; }
                sb.Append("[\n");
                for (int i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(",\n");
                    sb.Append(' ', (level + 1) * 2);
                    Write(sb, arr[i], level + 1);
                }
                sb.Append('\n').Append(' ', level * 2).Append(']');
                break;
            }
            default:
                throw new InvalidOperationException(
                    $"cannot serialize {value.GetType()}");
        }
    }

    /// <summary>json.dumps string escaping with ensure_ascii=False.</summary>
    static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < 0x20)
                        sb.Append($"\\u{(int)c:x4}");
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>Convert a parsed JSON value into the model above.</summary>
    public static object? FromJson(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.TryGetInt64(out long l)
            ? (object)l : v.GetDouble(),
        _ => v.GetRawText(),
    };
}

/// <summary>CPython-compatible float repr and round().</summary>
static class PyFloat
{
    public static string Repr(double d)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsPositiveInfinity(d)) return "inf";
        if (double.IsNegativeInfinity(d)) return "-inf";
        if (d == 0.0) return double.IsNegative(d) ? "-0.0" : "0.0";

        string sign = d < 0 ? "-" : "";
        string r = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        int eIdx = r.IndexOf('E');
        int exp = 0;
        string mantissa = r;
        if (eIdx >= 0)
        {
            exp = int.Parse(r[(eIdx + 1)..], CultureInfo.InvariantCulture);
            mantissa = r[..eIdx];
        }
        int dot = mantissa.IndexOf('.');
        string intPart = dot >= 0 ? mantissa[..dot] : mantissa;
        string fracPart = dot >= 0 ? mantissa[(dot + 1)..] : "";
        string digits = intPart + fracPart;
        int decpt = intPart.Length + exp;
        int lead = 0;
        while (lead < digits.Length - 1 && digits[lead] == '0') lead++;
        if (lead > 0)
        {
            digits = digits[lead..];
            decpt -= lead;
        }
        int trail = digits.Length;
        while (trail > 1 && digits[trail - 1] == '0') trail--;
        digits = digits[..trail];

        int sciExp = decpt - 1;
        if (sciExp < -4 || sciExp >= 16)
        {
            var sb = new StringBuilder(sign);
            sb.Append(digits[0]);
            if (digits.Length > 1) sb.Append('.').Append(digits[1..]);
            sb.Append('e').Append(sciExp >= 0 ? '+' : '-');
            sb.Append(Math.Abs(sciExp).ToString("D2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
        if (decpt <= 0)
            return sign + "0." + new string('0', -decpt) + digits;
        if (decpt >= digits.Length)
            return sign + digits + new string('0', decpt - digits.Length) + ".0";
        return sign + digits[..decpt] + "." + digits[decpt..];
    }

    /// <summary>Python round(x, 2): round-half-even on the exact binary
    /// value of the double.</summary>
    public static double Round2(double x)
    {
        if (x == 0.0 || double.IsNaN(x) || double.IsInfinity(x)) return x;
        long bits = BitConverter.DoubleToInt64Bits(x);
        bool negative = bits < 0;
        int expBits = (int)((bits >> 52) & 0x7ff);
        long frac = bits & ((1L << 52) - 1);
        BigInteger m;
        int e;
        if (expBits == 0) { m = frac; e = -1074; }
        else { m = frac | (1L << 52); e = expBits - 1075; }
        BigInteger num = m * 100;
        BigInteger q;
        if (e >= 0)
        {
            q = num << e;
        }
        else
        {
            BigInteger den = BigInteger.One << (-e);
            q = BigInteger.DivRem(num, den, out BigInteger rem);
            int cmp = (rem * 2).CompareTo(den);
            if (cmp > 0 || (cmp == 0 && !q.IsEven)) q += 1;
        }
        double result = (double)q / 100.0;
        return negative ? -result : result;
    }

    /// <summary>Python pct(): round(100.0 * part / whole, 2) if whole
    /// is truthy, else None.</summary>
    public static double? Pct(long part, double? whole)
    {
        if (whole == null || whole.Value == 0.0) return null;
        return Round2(100.0 * part / whole.Value);
    }

    /// <summary>f"{n:,}" thousands-separated integer formatting.</summary>
    public static string Comma(long n) =>
        n.ToString("#,0", CultureInfo.InvariantCulture);

    /// <summary>Format a coverage.json value the way an f-string would.</summary>
    public static string FmtValue(object? v, bool comma = false)
    {
        switch (v)
        {
            case null: return "None";
            case long l: return comma ? Comma(l) : l.ToString(CultureInfo.InvariantCulture);
            case int i: return comma ? Comma(i) : i.ToString(CultureInfo.InvariantCulture);
            case double d:
            {
                if (!comma) return Repr(d);
                string r = Repr(d);
                int dot = r.IndexOf('.');
                string intPart = dot >= 0 ? r[..dot] : r;
                if (long.TryParse(intPart, NumberStyles.Integer,
                                  CultureInfo.InvariantCulture, out long il) &&
                    !r.Contains('e'))
                    return dot >= 0 ? Comma(il) + r[dot..] : Comma(il);
                return r;
            }
            case bool b: return b ? "True" : "False";
            case string s: return s;
            default: return v.ToString()!;
        }
    }
}

// ---------------------------------------------------------------------------
// C# source scrubbing: remove comments and string/char literals so that
// mentions inside them (e.g. a test label "UsdGeomCube.GetSizeAttr()")
// are not mistaken for code.  Interpolation holes ($"...{expr}...") are
// real code and are kept.
// ---------------------------------------------------------------------------

static class Scrub
{
    static readonly Regex CharLiteral =
        new(@"'(?:\\.|[^'\\\n])'", RegexOptions.Compiled);

    public static bool IsCharLiteralAt(string src, int i, out int end)
    {
        Match m = CharLiteral.Match(src, i);
        if (m.Success && m.Index == i)
        {
            end = m.Index + m.Length;
            return true;
        }
        end = -1;
        return false;
    }

    /// <summary>If a string literal starts at i, describe it, else null.
    /// Returns (dollars, verbatim, quoteStart, quoteCount). Handles
    /// "...", $"...", @"...", $@"...", @$"...", and raw strings with
    /// three or more quotes (optionally $-prefixed).</summary>
    public static (int Dollars, bool Verbatim, int QuoteStart, int Quotes)?
        StringPrefix(string src, int i)
    {
        int j = i, dollars = 0;
        bool verbatim = false;
        while (j < src.Length && (src[j] == '$' || src[j] == '@'))
        {
            if (src[j] == '$') dollars++;
            else verbatim = true;
            j++;
        }
        if (j >= src.Length || src[j] != '"') return null;
        if (j == i && src[i] != '"') return null;
        int quotes = 0;
        while (j + quotes < src.Length && src[j + quotes] == '"') quotes++;
        return (dollars, verbatim, j, quotes);
    }

    /// <summary>If a comment starts at i, return its end index, else null.</summary>
    public static int? SkipComment(string src, int i)
    {
        if (src.AsSpan(i).StartsWith("//"))
        {
            int end = src.IndexOf('\n', i);
            return end < 0 ? src.Length : end;
        }
        if (src.AsSpan(i).StartsWith("/*"))
        {
            int end = src.IndexOf("*/", i + 2, StringComparison.Ordinal);
            return end < 0 ? src.Length : end + 2;
        }
        return null;
    }

    /// <summary>Consume the string literal at i. Returns (end index,
    /// [raw interpolation-hole code, ...]).</summary>
    public static (int End, List<string> Holes) ConsumeString(string src, int i)
    {
        var (dollars, verbatim, qstart, quotes) = StringPrefix(src, i)!.Value;
        var holes = new List<string>();
        if (quotes == 2)  // empty string ""
            return (qstart + 2, holes);
        bool raw = quotes >= 3;
        int j = qstart + quotes;
        int n = src.Length;
        string quoteRun = new('"', quotes);
        while (j < n)
        {
            if (raw && src.AsSpan(j).StartsWith(quoteRun))
                return (j + quotes, holes);
            char c = src[j];
            if (!raw && !verbatim && c == '\\')
            {
                j += 2;
                continue;
            }
            if (!raw && c == '"')
            {
                if (verbatim && src.AsSpan(j).StartsWith("\"\""))
                {
                    j += 2;
                    continue;
                }
                return (j + 1, holes);
            }
            if (dollars > 0 && c == '{')
            {
                int run = 0;
                while (j + run < n && src[j + run] == '{') run++;
                if (run >= dollars)
                {
                    // Excess braces are literal; the last `dollars` open a hole.
                    int holeStart = j + run;
                    var (holeCode, newJ) = ConsumeHole(src, holeStart, dollars);
                    holes.Add(holeCode);
                    j = newJ;
                    continue;
                }
                j += run;
                continue;
            }
            if (dollars > 0 && c == '}')  // literal closing brace(s)
            {
                while (j < n && src[j] == '}') j++;
                continue;
            }
            j++;
        }
        return (n, holes);  // unterminated: consume the rest
    }

    /// <summary>Consume an interpolation hole body starting just after
    /// its '{'s. Returns (raw hole code, index just past the closing
    /// brace(s)). Nested braces, strings, char literals and comments
    /// are skipped correctly; the raw code is scrubbed by the caller.</summary>
    public static (string Code, int End) ConsumeHole(string src, int i, int dollars)
    {
        int depth = 1, j = i, n = src.Length;
        while (j < n)
        {
            int? end = SkipComment(src, j);
            if (end != null)
            {
                j = end.Value;
                continue;
            }
            if (StringPrefix(src, j) != null)
            {
                var (e, _) = ConsumeString(src, j);
                j = e;
                continue;
            }
            if (IsCharLiteralAt(src, j, out int charEnd))
            {
                j = charEnd;
                continue;
            }
            char c = src[j];
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                if (depth == 1)
                {
                    int run = 0;
                    while (j + run < n && src[j + run] == '}') run++;
                    if (run >= dollars)
                        return (src[i..j], j + dollars);
                    j += run;
                    continue;
                }
                depth--;
            }
            j++;
        }
        return (src[i..], n);
    }

    /// <summary>Remove comments and literals, keeping interpolation-hole
    /// code. Newlines are preserved so line structure stays
    /// recognisable.</summary>
    public static string ScrubCSharp(string src)
    {
        var outSb = new StringBuilder();
        int i = 0, n = src.Length;
        while (i < n)
        {
            int? end = SkipComment(src, i);
            if (end != null)
            {
                foreach (char ch in src.AsSpan(i, end.Value - i))
                    outSb.Append(ch == '\n' ? '\n' : ' ');
                i = end.Value;
                continue;
            }
            if (StringPrefix(src, i) != null)
            {
                var (e, holes) = ConsumeString(src, i);
                outSb.Append(' ');
                foreach (string hole in holes)
                {
                    outSb.Append(ScrubCSharp(hole));
                    outSb.Append(' ');
                }
                int newlines = 0;
                foreach (char ch in src.AsSpan(i, e - i))
                    if (ch == '\n') newlines++;
                outSb.Append('\n', newlines);
                i = e;
                continue;
            }
            if (IsCharLiteralAt(src, i, out int literalEnd))
            {
                outSb.Append("''");
                i = literalEnd;
                continue;
            }
            outSb.Append(src[i]);
            i++;
        }
        return outSb.ToString();
    }
}

// ---------------------------------------------------------------------------
// Generated.cs parsing
// ---------------------------------------------------------------------------

sealed record MethodSig(string ClassName, string Name, string ReturnType,
                        string[] ParamTypes, bool IsStatic);

sealed class GeneratedApi
{
    public List<string> Classes = new();
    public List<MethodSig> Methods = new();
    public int CtorSignatures;                 // public ctor overload variants
    public HashSet<string> CtorClasses = new();
    public int InternalHandleCtors;            // excluded plumbing ctors
    // (class, name) -> signatures; name -> classes having it
    public Dictionary<(string, string), List<MethodSig>> ByPair = new();
    public Dictionary<string, HashSet<string>> ClassesByMethod = new();

    public HashSet<(string, string)> UniquePairs => new(ByPair.Keys);
    public HashSet<string> DistinctMethodNames => new(ClassesByMethod.Keys);
}

static partial class CoverageTool
{
    // Module buckets, longest prefix first so e.g. UsdGeom wins over Usd.
    public static readonly string[] ModulePrefixes =
        { "UsdGeom", "UsdShade", "UsdLux", "UsdSkel", "UsdVol", "UsdUI", "Sdf", "Usd" };

    public static readonly string[] Caveats =
    {
        "Static source scan only: calls in dead code, disabled #if branches, " +
        "or helpers that are never invoked are still counted; code paths " +
        "taken at runtime are not verified.",
        "Overloads collapse: one mapped (class, methodName) pair may stand " +
        "for several exercised C++ overloads, so mapped pairs vs the " +
        "8,850 generated C++ methods is a lower-bound-ish estimate, " +
        "not a percentage of C++ methods proven exercised.",
        "Chained calls (a.B().C()), indexed receivers (xs[0].M()), " +
        "property-chain receivers (a.B.M()), bare/using-static calls, " +
        "extension methods, and reflection/dynamic calls are not mapped; " +
        "chained/indexed call sites are counted separately.",
        "Receiver types are inferred heuristically (declarations, new, " +
        "static factories, unambiguous generated return types, foreach " +
        "elements, parameters). Same-named variables in different scopes " +
        "of one file are pooled; a call is mapped only if exactly one " +
        "candidate type has the method.",
        "A static call to a method that is not in Generated.cs (a " +
        "hand-written convenience partial such as UsdStage.OpenWasi) is " +
        "assumed to return its own class for inference purposes; this " +
        "heuristic is counted separately in the inference stats and can " +
        "mis-type a variable.",
        "Convenience partials and generic helpers that share a name with " +
        "a generated method (e.g. UsdAttribute.Get<T>()) credit the " +
        "generated (class, methodName) pair even though that exact " +
        "signature is not generated; convenience methods with no " +
        "generated namesake are unmapped even if they call generated " +
        "code underneath.",
        "Property accesses are not counted (the generated surface is " +
        "methods and constructors only); constructors are reported " +
        "separately and excluded from method pairs.",
        "Helper-mediated calls count once per distinct pair regardless of " +
        "how often the helper runs; calls inside generic helpers whose " +
        "receiver type cannot be inferred are missed.",
    };

    public static string ModuleOf(string className)
    {
        foreach (string prefix in ModulePrefixes)
            if (className.StartsWith(prefix))
                return prefix;
        return "other";
    }

    static readonly Regex ClassDecl = new(
        @"^public\s+(?:sealed\s+|partial\s+|abstract\s+|static\s+)*class\s+(\w+)",
        RegexOptions.Compiled);
    static readonly Regex CtorSigRe = new(
        @"^public\s+(\w+)\s*\((.*)\)\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);
    static readonly Regex MethodSigRe = new(
        @"^public\s+(static\s+)?(.+?)\s+(\w+)(?:<[^>]*>)?\s*\((.*)\)\s*(?:where\b.*)?$",
        RegexOptions.Compiled | RegexOptions.Singleline);
    static readonly Regex InternalCtorRe = new(
        @"^internal\s+(\w+)\s*\(", RegexOptions.Compiled);

    static Match MatchAtStart(Regex re, string s)
    {
        Match m = re.Match(s);
        return m.Success && m.Index == 0 ? m : Match.Empty;
    }

    static int CountChar(string s, char c)
    {
        int n = 0;
        foreach (char ch in s) if (ch == c) n++;
        return n;
    }

    /// <summary>Split on sep occurrences not nested in &lt;&gt;, (), [] or {}.</summary>
    public static List<string> SplitTopLevel(string text, char sep = ',')
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (int idx = 0; idx < text.Length; idx++)
        {
            char ch = text[idx];
            if (ch is '<' or '(' or '[' or '{') depth++;
            else if (ch is '>' or ')' or ']' or '}') depth--;
            else if (ch == sep && depth == 0)
            {
                parts.Add(text[start..idx]);
                start = idx + 1;
            }
        }
        parts.Add(text[start..]);
        return parts.Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
    }

    static readonly Regex AttributePrefix =
        new(@"^\[[^\]]*\]\s*", RegexOptions.Compiled);

    /// <summary>Extract parameter types from a C# parameter list.</summary>
    public static string[] ParamTypes(string parameters)
    {
        var types = new List<string>();
        foreach (string rawParam in SplitTopLevel(parameters))
        {
            string param = rawParam;
            // Drop a top-level default value.
            int depth = 0, cut = param.Length;
            for (int idx = 0; idx < param.Length; idx++)
            {
                char ch = param[idx];
                if (ch is '<' or '(' or '[' or '{') depth++;
                else if (ch is '>' or ')' or ']' or '}') depth--;
                else if (ch == '=' && depth == 0) { cut = idx; break; }
            }
            param = param[..cut].Trim();
            Match attr = AttributePrefix.Match(param);
            if (attr.Success) param = param[attr.Length..];
            // Split into whitespace-separated tokens at nesting depth 0;
            // the last token is the parameter name, the rest is the type.
            var tokens = new List<string>();
            depth = 0;
            int start = 0;
            for (int idx = 0; idx < param.Length; idx++)
            {
                char ch = param[idx];
                if (ch is '<' or '(' or '[' or '{') depth++;
                else if (ch is '>' or ')' or ']' or '}') depth--;
                else if (char.IsWhiteSpace(ch) && depth == 0)
                {
                    if (start < idx) tokens.Add(param[start..idx]);
                    start = idx + 1;
                }
            }
            if (start < param.Length) tokens.Add(param[start..]);
            tokens = tokens.Where(t => t is not ("out" or "ref" or "in" or
                                        "params" or "this" or "scoped")).ToList();
            if (tokens.Count >= 2)
                types.Add(string.Join(" ", tokens.Take(tokens.Count - 1)));
            else if (tokens.Count == 1)
                types.Add(tokens[0]);
        }
        return types.ToArray();
    }

    /// <summary>Parse classes and public method/ctor signatures from
    /// Generated.cs. The generator emits one signature per line, but
    /// wrapped signatures are accumulated until their parentheses
    /// balance, so formatting changes do not silently drop methods.</summary>
    public static GeneratedApi ParseGenerated(string path)
    {
        var api = new GeneratedApi();
        string? current = null;
        string pending = "";
        foreach (string rawLine in File.ReadAllLines(path, new UTF8Encoding(false, true)))
        {
            string line = rawLine.Trim();
            if (pending.Length > 0)
            {
                pending += " " + line;
                if (CountChar(pending, '(') <= CountChar(pending, ')'))
                {
                    line = pending;
                    pending = "";
                }
                else continue;
            }
            Match m = MatchAtStart(ClassDecl, line);
            if (m.Success)
            {
                current = m.Groups[1].Value;
                api.Classes.Add(current);
                continue;
            }
            if (current == null || line.StartsWith("//")) continue;
            m = MatchAtStart(InternalCtorRe, line);
            if (m.Success && m.Groups[1].Value == current)
            {
                api.InternalHandleCtors++;
                continue;
            }
            if (!line.StartsWith("public ") || !line.Contains('(')) continue;
            if (CountChar(line, '(') > CountChar(line, ')'))
            {
                pending = line;
                continue;
            }
            m = MatchAtStart(CtorSigRe, line);
            if (m.Success && m.Groups[1].Value == current)
            {
                api.CtorSignatures++;
                api.CtorClasses.Add(current);
                continue;
            }
            m = MatchAtStart(MethodSigRe, line);
            if (m.Success)
            {
                var sig = new MethodSig(
                    current,
                    m.Groups[3].Value,
                    m.Groups[2].Value.Trim(),
                    ParamTypes(m.Groups[4].Value),
                    m.Groups[1].Success);
                api.Methods.Add(sig);
                if (!api.ByPair.TryGetValue((current, sig.Name), out var list))
                    api.ByPair[(current, sig.Name)] = list = new List<MethodSig>();
                list.Add(sig);
                if (!api.ClassesByMethod.TryGetValue(sig.Name, out var classes))
                    api.ClassesByMethod[sig.Name] = classes = new HashSet<string>();
                classes.Add(current);
            }
        }
        api.Classes.Sort(StringComparer.Ordinal);
        return api;
    }

    // -----------------------------------------------------------------------
    // Return-type interpretation for receiver inference
    // -----------------------------------------------------------------------

    static readonly Regex CollectionRe = new(
        @"^(?:[\w.]+\.)?(?:IReadOnlyList|IReadOnlyCollection|List|IEnumerable|ICollection|HashSet)<(.+)>$",
        RegexOptions.Compiled);

    /// <summary>Classify a generated return type for inference. Returns
    /// ("value", class) if it returns a generated class, ("element",
    /// class) if it returns a collection/array of one, or null.</summary>
    public static (string Kind, string Cls)? ClassifyReturn(
        string returnType, HashSet<string> classSet)
    {
        string rt = returnType.Trim().TrimEnd('?').Trim();
        Match m = CollectionRe.Match(rt);
        if (m.Success)
        {
            string inner = m.Groups[1].Value.Trim().TrimEnd('?');
            inner = inner[(inner.LastIndexOf('.') + 1)..];
            if (classSet.Contains(inner)) return ("element", inner);
            return null;
        }
        if (rt.EndsWith("[]"))
        {
            string inner = rt[..^2].Trim().TrimEnd('?');
            inner = inner[(inner.LastIndexOf('.') + 1)..];
            if (classSet.Contains(inner)) return ("element", inner);
            return null;
        }
        string name = rt[(rt.LastIndexOf('.') + 1)..];
        if (classSet.Contains(name)) return ("value", name);
        return null;
    }

    /// <summary>Unambiguous inference from calling className.method:
    /// the verdict only if *every* generated overload agrees on it;
    /// mixed/ambiguous returns yield null.</summary>
    public static (string Kind, string Cls)? InferredReturn(
        GeneratedApi api, HashSet<string> classSet, string className, string method)
    {
        if (!api.ByPair.TryGetValue((className, method), out var sigs) ||
            sigs.Count == 0)
            return null;
        var verdicts = new HashSet<(string, string)?>();
        foreach (MethodSig s in sigs)
        {
            var v = ClassifyReturn(s.ReturnType, classSet);
            verdicts.Add(v == null ? null : (v.Value.Kind, v.Value.Cls));
        }
        if (verdicts.Count == 1)
        {
            var only = verdicts.First();
            return only == null ? null : (only.Value.Item1, only.Value.Item2);
        }
        return null;
    }
}

// ---------------------------------------------------------------------------
// Test-source scanning
// ---------------------------------------------------------------------------

sealed class FileScan
{
    public string PathLabel = "";
    public HashSet<string> NamedClasses = new();
    public HashSet<string> CtorClasses = new();
    // variable -> candidate generated types (pooled across scopes)
    public Dictionary<string, HashSet<string>> VarTypes = new();
    // variable -> candidate element types if it holds a collection
    public Dictionary<string, HashSet<string>> VarElements = new();
    public Dictionary<string, long> InferenceSources = new();
    public List<(string Receiver, string Method)> Calls = new();
    public List<string> ChainedCalls = new();
}

readonly record struct Verdict(string Kind, string Cls);

sealed class TestScanner
{
    const string GenericArgs = @"(?:\s*<(?:[^<>]|<[^<>]*>)*>)?";

    readonly GeneratedApi _api;
    readonly HashSet<string> _classSet;
    readonly Regex _namedRe, _ctorRe, _explicitRe, _collectionDeclRe,
        _patternRe, _castRe, _asRe, _assignRe, _foreachVarRe;

    static readonly Regex CallRe =
        new(@"(\w+)\s*\??\.\s*(\w+)" + GenericArgs + @"\s*\(", RegexOptions.Compiled);
    static readonly Regex ChainedCallRe =
        new(@"[)\]]\s*\??\.\s*(\w+)" + GenericArgs + @"\s*\(", RegexOptions.Compiled);
    static readonly Regex NewCollectionRe = new(
        @"\Anew\s+(?:\w+\.)?(?:IReadOnlyList|List|IEnumerable|ICollection|HashSet)<(?:\w+\.)?(\w+)>\s*(?:\(|\{)",
        RegexOptions.Compiled);
    static readonly Regex NewRe = new(
        @"\Anew\s+(?:\w+\.)?(\w+)\s*(?:\(|\{)", RegexOptions.Compiled);
    static readonly Regex ChainStartRe = new(
        @"\A(?:\w+\.)?(\w+)\s*\??\.\s*(\w+)" + GenericArgs + @"\s*\(",
        RegexOptions.Compiled);
    static readonly Regex ChainLinkRe = new(
        @"\A\??\.\s*(\w+)" + GenericArgs + @"\s*\(", RegexOptions.Compiled);
    static readonly Regex LoneRe =
        new(@"\A(\w+)\s*(?:;|\)|,|\n)", RegexOptions.Compiled);
    static readonly Regex WordOnlyRe = new(@"\A\w+\z", RegexOptions.Compiled);

    public TestScanner(GeneratedApi api)
    {
        _api = api;
        _classSet = new HashSet<string>(api.Classes);
        string alt = string.Join("|", api.Classes
            .OrderByDescending(c => c.Length)
            .Select(Regex.Escape));
        _namedRe = new Regex(@"\b(" + alt + @")\b");
        _ctorRe = new Regex(@"\bnew\s+(?:\w+\.)?(" + alt + @")\s*(?:\(|\{)");
        // Explicit declaration / parameter / foreach / field / property:
        //   UsdPrim prim = ... ;  (UsdPrim prim)  foreach (UsdPrim p in ..)
        // The terminator requirement excludes method declarations
        // (name followed by '(') and casts.
        _explicitRe = new Regex(
            @"\b(?:\w+\.)?(" + alt + @")(\?|\[\])?\s+(\w+)\s*" +
            @"(?==(?!=)|;|,|\)|\bin\b|\{|=>)");
        _collectionDeclRe = new Regex(
            @"\b(?:IReadOnlyList|IReadOnlyCollection|List|IEnumerable|" +
            @"ICollection|HashSet)<(?:\w+\.)?(" + alt + @")>\s+(\w+)\s*" +
            @"(?==(?!=)|;|,|\)|\bin\b)");
        _patternRe = new Regex(@"\bis\s+(?:\w+\.)?(" + alt + @")\s+(\w+)\b");
        _castRe = new Regex(@"\bvar\s+(\w+)\s*=\s*\(\s*(?:\w+\.)?(" + alt + @")\s*\)");
        _asRe = new Regex(@"\bvar\s+(\w+)\s*=[^\n;]*?\bas\s+(?:\w+\.)?(" + alt + @")\b");
        // Assignment prefix (var / using var / plain).  Only the prefix
        // is matched; the RHS expression that follows is resolved by
        // ResolveChain, which parses just the leading call chain and
        // ignores the rest of the statement.
        _assignRe = new Regex(
            @"(?:\busing\s+)?(?:\bvar\s+)?(?<![\w.])(\w+)\s*=(?![=>])\s*" +
            @"(?:await\s+)?");
        _foreachVarRe = new Regex(@"\bforeach\s*\(\s*var\s+(\w+)\s+in\s+");
    }

    // -- inference helpers ---------------------------------------------------

    static bool Add(FileScan scan, Dictionary<string, HashSet<string>> table,
                    string var, string cls, string source)
    {
        if (!table.TryGetValue(var, out var set))
            table[var] = set = new HashSet<string>();
        if (set.Contains(cls)) return false;
        set.Add(cls);
        scan.InferenceSources[source] =
            scan.InferenceSources.GetValueOrDefault(source) + 1;
        return true;
    }

    Verdict? Inferred(string className, string method)
    {
        var v = CoverageTool.InferredReturn(_api, _classSet, className, method);
        return v == null ? null : new Verdict(v.Value.Kind, v.Value.Cls);
    }

    /// <summary>Resolve an RHS/foreach expression to a type verdict.
    /// Handles:  new Class(...)  |  new List&lt;Class&gt;(...)
    /// Class.Method(...).Method(...)  |  receiver.Method(...)....
    /// Returns (kind, class, source) where kind is "value" or
    /// "element", or null.  Any ambiguous or unknown step makes the
    /// whole chain unknown -- a wrong type is worse than no type.
    /// Trailing statement text after the chain is ignored, unless an
    /// operator follows the chain (``a.B() + c``), in which case the
    /// expression type is not the call's return type.</summary>
    (Verdict Verdict, string Source)? ResolveChain(FileScan scan, string expr)
    {
        expr = expr.Trim();
        Match m = NewCollectionRe.Match(expr);
        if (m.Success)
        {
            string g = m.Groups[1].Value;
            return _classSet.Contains(g)
                ? (new Verdict("element", g), "new") : null;
        }
        m = NewRe.Match(expr);
        if (m.Success)
        {
            string g = m.Groups[1].Value;
            return _classSet.Contains(g)
                ? (new Verdict("value", g), "new") : null;
        }
        m = ChainStartRe.Match(expr);
        if (!m.Success) return null;
        string receiver = m.Groups[1].Value, method = m.Groups[2].Value;
        string source = "call-return";
        Verdict? verdict;
        if (_classSet.Contains(receiver) && !scan.VarTypes.ContainsKey(receiver))
        {
            verdict = Inferred(receiver, method);
            if (verdict == null &&
                !_api.ByPair.ContainsKey((receiver, method)))
            {
                // Convenience-partial factory heuristic (see CAVEATS).
                verdict = new Verdict("value", receiver);
                source = "static-self-return-heuristic";
            }
        }
        else
        {
            var verdicts = new HashSet<Verdict?>();
            if (scan.VarTypes.TryGetValue(receiver, out var candidates))
                foreach (string cls in candidates)
                    verdicts.Add(Inferred(cls, method));
            verdict = verdicts.Count == 1 ? verdicts.First() : null;
        }
        // Follow further .Method(...) links in the chain.
        string rest = expr[(m.Length - 1)..];  // starts at the call's '('
        while (verdict != null)
        {
            int? close = CoverageTool.MatchingParen(rest, 0);
            if (close == null) return null;
            string tail = rest[(close.Value + 1)..].TrimStart();
            Match link = ChainLinkRe.Match(tail);
            if (!link.Success)
            {
                if (tail.Length > 0 && "+-*/%?:&|^<>=".Contains(tail[0]))
                    return null;  // combined expression, not a plain call
                return (verdict.Value, source);
            }
            if (verdict.Value.Kind != "value")
                return null;  // calling a method on a collection: give up
            verdict = Inferred(verdict.Value.Cls, link.Groups[1].Value);
            source = "call-return";
            rest = tail[(link.Length - 1)..];
        }
        return null;
    }

    bool InferOnce(FileScan scan, string src)
    {
        bool changed = false;
        foreach (Match m in _explicitRe.Matches(src))
        {
            string cls = m.Groups[1].Value, suffix = m.Groups[2].Value,
                   var = m.Groups[3].Value;
            var table = suffix == "[]" ? scan.VarElements : scan.VarTypes;
            changed |= Add(scan, table, var, cls, "explicit-type");
        }
        foreach (Match m in _collectionDeclRe.Matches(src))
            changed |= Add(scan, scan.VarElements, m.Groups[2].Value,
                           m.Groups[1].Value, "explicit-type");
        foreach (Match m in _patternRe.Matches(src))
            changed |= Add(scan, scan.VarTypes, m.Groups[2].Value,
                           m.Groups[1].Value, "pattern-match");
        foreach (Match m in _castRe.Matches(src))
            changed |= Add(scan, scan.VarTypes, m.Groups[1].Value,
                           m.Groups[2].Value, "cast");
        foreach (Match m in _asRe.Matches(src))
            changed |= Add(scan, scan.VarTypes, m.Groups[1].Value,
                           m.Groups[2].Value, "cast");
        foreach (Match m in _assignRe.Matches(src))
        {
            string var = m.Groups[1].Value;
            if (var is "if" or "while" or "for" or "return" or "case")
                continue;
            int rhsStart = m.Index + m.Length;
            string rhs = src.Substring(rhsStart,
                Math.Min(1000, src.Length - rhsStart));
            Match lone = LoneRe.Match(rhs);
            if (lone.Success)  // var copy = otherVariable;
            {
                string other = lone.Groups[1].Value;
                if (scan.VarTypes.TryGetValue(other, out var types))
                    foreach (string cls in types.ToList())
                        changed |= Add(scan, scan.VarTypes, var, cls, "copy");
                if (scan.VarElements.TryGetValue(other, out var elements))
                    foreach (string cls in elements.ToList())
                        changed |= Add(scan, scan.VarElements, var, cls, "copy");
                continue;
            }
            var verdict = ResolveChain(scan, rhs);
            if (verdict == null) continue;
            var table = verdict.Value.Verdict.Kind == "value"
                ? scan.VarTypes : scan.VarElements;
            changed |= Add(scan, table, var, verdict.Value.Verdict.Cls,
                           verdict.Value.Source);
        }
        foreach (Match m in _foreachVarRe.Matches(src))
        {
            string var = m.Groups[1].Value;
            // Expression runs to the ')' matching foreach's '('.
            int openParen = src.LastIndexOf('(', m.Index + m.Length - 1);
            int? close = CoverageTool.MatchingParen(src, openParen);
            if (close == null) continue;
            string expr = src.Substring(m.Index + m.Length,
                close.Value - (m.Index + m.Length)).Trim();
            if (WordOnlyRe.IsMatch(expr))
            {
                if (scan.VarElements.TryGetValue(expr, out var elements))
                    foreach (string cls in elements.ToList())
                        changed |= Add(scan, scan.VarTypes, var, cls,
                                       "foreach-element");
                continue;
            }
            var verdict = ResolveChain(scan, expr);
            if (verdict != null && verdict.Value.Verdict.Kind == "element")
                changed |= Add(scan, scan.VarTypes, var,
                               verdict.Value.Verdict.Cls, "foreach-element");
        }
        return changed;
    }

    // -- main entry ----------------------------------------------------------

    public FileScan Scan(string pathLabel, string source)
    {
        string src = Scrub.ScrubCSharp(source);
        var scan = new FileScan { PathLabel = pathLabel };
        foreach (Match m in _namedRe.Matches(src))
            scan.NamedClasses.Add(m.Groups[1].Value);
        foreach (Match m in _ctorRe.Matches(src))
            scan.CtorClasses.Add(m.Groups[1].Value);
        // Fixpoint: later declarations may depend on earlier inferences
        // (var b = a.M(); var c = b.N();).  Sets only grow, so this
        // terminates; the cap is just belt-and-braces.
        for (int i = 0; i < 20; i++)
            if (!InferOnce(scan, src))
                break;
        foreach (Match m in CallRe.Matches(src))
            scan.Calls.Add((m.Groups[1].Value, m.Groups[2].Value));
        foreach (Match m in ChainedCallRe.Matches(src))
            scan.ChainedCalls.Add(m.Groups[1].Value);
        return scan;
    }
}

// ---------------------------------------------------------------------------
// Aggregation
// ---------------------------------------------------------------------------

sealed record ReportInputs(string Generated, string Tests, string? CoverageJson);

sealed class ReportData
{
    public required ReportInputs Inputs;
    // generated
    public int Classes, MethodSignatures, UniquePairs, DistinctNames,
        CtorSignatures, ClassesWithCtor, InternalCtors;
    public JObj? CoverageSubset;
    public object? CovClasses, CovMethodsTotal, CovMethodsGenerated,
        CovCtorsTotal, CovCtorsGenerated;
    // tests
    public int FilesScanned;
    public List<string> Files = new();
    public int ClassesTouched;
    public double? ClassesTouchedPct;
    public int ClassesNamed;
    public List<string> TouchedOnlyViaInference = new();
    public List<string> TouchedClassNames = new();
    public int CtorClassesExercised;
    public List<string> CtorClassNames = new();
    public int DistinctInvoked, DistinctInvokedInApi;
    public int MappedPairs;
    public double? MappedPctUnique, MappedPctCpp;
    public long SignatureCeiling;
    public List<string> MappedPairNames = new();
    public long CallReceiver, CallMapped, CallUnmappedKnown,
        CallUnmappedUnknown, CallUnmappedAmbiguous, CallChained;
    public long VariablesTyped;
    public List<KeyValuePair<string, long>> AssignmentsBySource = new();
    public List<(string Module, int ClassesTotal, int ClassesTouched,
                 int PairsTotal, int Mapped)> PerModule = new();
    public List<(string Name, long Count)> TopUnmappedNames = new(),
        TopUnmappedInApi = new();
    public List<(string Cls, string Method, long Count)> TopUnmappedOnKnown =
        new();

    public JObj ToJsonModel()
    {
        var gen = new JObj
        {
            { "classes", Classes },
            { "method_signatures_csharp", MethodSignatures },
            { "unique_class_method_pairs", UniquePairs },
            { "distinct_method_names", DistinctNames },
            { "public_ctor_signatures_csharp", CtorSignatures },
            { "classes_with_public_ctor", ClassesWithCtor },
            { "internal_handle_ctors_excluded", InternalCtors },
            { "coverage_json", CoverageSubset },
        };
        var callSites = new JObj
        {
            { "receiver_calls", CallReceiver },
            { "mapped", CallMapped },
            { "unmapped_known_receiver", CallUnmappedKnown },
            { "unmapped_unknown_receiver", CallUnmappedUnknown },
            { "unmapped_ambiguous_receiver", CallUnmappedAmbiguous },
            { "chained_or_indexed_calls", CallChained },
        };
        var assignments = new JObj();
        foreach (var kv in AssignmentsBySource)
            assignments.Add(kv.Key, kv.Value);
        var inference = new JObj
        {
            { "variables_typed", VariablesTyped },
            { "assignments_by_source", assignments },
        };
        var perModule = new JObj();
        foreach (var pm in PerModule)
        {
            perModule.Add(pm.Module, new JObj
            {
                { "classes_total", pm.ClassesTotal },
                { "classes_touched", pm.ClassesTouched },
                { "unique_pairs_total", pm.PairsTotal },
                { "mapped_pairs", pm.Mapped },
            });
        }
        var tests = new JObj
        {
            { "files_scanned", FilesScanned },
            { "files", new JArr(Files.Select(f => (object?)f)) },
            { "classes_touched", ClassesTouched },
            { "classes_touched_pct", ClassesTouchedPct },
            { "classes_named_in_source", ClassesNamed },
            { "classes_touched_only_via_inference",
              new JArr(TouchedOnlyViaInference.Select(f => (object?)f)) },
            { "touched_class_names",
              new JArr(TouchedClassNames.Select(f => (object?)f)) },
            { "ctor_classes_exercised", CtorClassesExercised },
            { "ctor_class_names",
              new JArr(CtorClassNames.Select(f => (object?)f)) },
            { "distinct_invoked_method_names", DistinctInvoked },
            { "distinct_invoked_names_in_generated_api", DistinctInvokedInApi },
            { "mapped_pairs", MappedPairs },
            { "mapped_pairs_pct_of_unique_pairs", MappedPctUnique },
            { "estimated_exercised_cpp_methods_lower_bound", MappedPairs },
            { "mapped_pairs_pct_of_cpp_methods_generated", MappedPctCpp },
            { "mapped_pair_csharp_signature_ceiling", SignatureCeiling },
            { "mapped_pair_names",
              new JArr(MappedPairNames.Select(f => (object?)f)) },
            { "call_sites", callSites },
            { "inference", inference },
            { "per_module", perModule },
            { "top_unmapped_invoked_names", TopList(TopUnmappedNames) },
            { "top_unmapped_names_in_generated_api", TopList(TopUnmappedInApi) },
            { "top_unmapped_on_known_generated_receivers", new JArr(
                TopUnmappedOnKnown.Select(t => (object?)new JObj
                {
                    { "receiver_class", t.Cls },
                    { "method", t.Method },
                    { "call_sites", t.Count },
                })) },
        };
        return new JObj
        {
            { "inputs", new JObj
                {
                    { "generated", Inputs.Generated },
                    { "tests", Inputs.Tests },
                    { "coverage_json", Inputs.CoverageJson },
                } },
            { "generated", gen },
            { "tests", tests },
            { "caveats", new JArr(
                CoverageTool.Caveats.Select(c => (object?)c)) },
        };
    }

    static JArr TopList(List<(string Name, long Count)> items) =>
        new(items.Select(t => (object?)new JObj
        {
            { "method", t.Name },
            { "call_sites", t.Count },
        }));
}

static partial class CoverageTool
{
    /// <summary>Index of the ')' matching src[openIndex] == '(', or
    /// null. Safe on scrubbed source: parentheses inside
    /// literals/comments are already gone.</summary>
    public static int? MatchingParen(string src, int openIndex)
    {
        int depth = 0;
        for (int idx = openIndex; idx < src.Length; idx++)
        {
            if (src[idx] == '(') depth++;
            else if (src[idx] == ')')
            {
                depth--;
                if (depth == 0) return idx;
            }
        }
        return null;
    }

    public static List<string> CollectTestFiles(string testsPath)
    {
        if (File.Exists(testsPath))
            return new List<string> { testsPath };
        var result = new List<string>();
        foreach (string p in Directory.EnumerateFiles(
                     testsPath, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(testsPath, p);
            var parts = rel.Split(Path.DirectorySeparatorChar,
                                  Path.AltDirectorySeparatorChar);
            if (parts.Contains("obj") || parts.Contains("bin")) continue;
            result.Add(p);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    static object? CovGet(JsonElement? cov, string key)
    {
        if (cov == null || cov.Value.ValueKind != JsonValueKind.Object)
            return null;
        return cov.Value.TryGetProperty(key, out JsonElement v)
            ? PyJson.FromJson(v) : null;
    }

    static double? CovNumber(object? v) => v switch
    {
        long l => l,
        int i => i,
        double d => d,
        _ => null,
    };

    public static ReportData BuildReport(
        GeneratedApi api, List<FileScan> scans, JsonElement? coverageJson,
        ReportInputs inputs, int topN)
    {
        var classSet = new HashSet<string>(api.Classes);
        var named = new HashSet<string>();
        var ctorUsed = new HashSet<string>();
        var inferenceSources = new Dictionary<string, long>();
        long variablesTyped = 0;
        foreach (FileScan scan in scans)
        {
            named.UnionWith(scan.NamedClasses);
            ctorUsed.UnionWith(scan.CtorClasses);
            foreach (var kv in scan.InferenceSources)
                inferenceSources[kv.Key] =
                    inferenceSources.GetValueOrDefault(kv.Key) + kv.Value;
            variablesTyped += scan.VarTypes.Count;
        }

        var mappedPairs = new HashSet<(string, string)>();
        var invokedNames = new HashSet<string>();
        var callSites = new Dictionary<string, long>();
        long Site(string key) => callSites.GetValueOrDefault(key);
        void Bump(string key) => callSites[key] = Site(key) + 1;
        var unmappedNames = new Dictionary<string, long>();
        var unmappedOnKnown = new Dictionary<(string, string), long>();
        var inferredReceiverClasses = new HashSet<string>();

        foreach (FileScan scan in scans)
        {
            foreach (var (receiver, method) in scan.Calls)
            {
                invokedNames.Add(method);
                Bump("receiver_calls");
                HashSet<string>? candidates = null;
                if (scan.VarTypes.TryGetValue(receiver, out var vt))
                {
                    candidates = new HashSet<string>(vt);
                    inferredReceiverClasses.UnionWith(candidates);
                }
                else if (classSet.Contains(receiver))
                {
                    candidates = new HashSet<string> { receiver };
                }
                if (candidates == null || candidates.Count == 0)
                {
                    Bump("unmapped_unknown_receiver");
                    unmappedNames[method] =
                        unmappedNames.GetValueOrDefault(method) + 1;
                    continue;
                }
                var hits = candidates
                    .Where(c => api.ByPair.ContainsKey((c, method))).ToList();
                if (hits.Count == 1)
                {
                    mappedPairs.Add((hits[0], method));
                    Bump("mapped");
                }
                else if (hits.Count > 1)
                {
                    Bump("unmapped_ambiguous_receiver");
                    unmappedNames[method] =
                        unmappedNames.GetValueOrDefault(method) + 1;
                }
                else
                {
                    Bump("unmapped_known_receiver");
                    unmappedNames[method] =
                        unmappedNames.GetValueOrDefault(method) + 1;
                    foreach (string cls in candidates)
                        unmappedOnKnown[(cls, method)] =
                            unmappedOnKnown.GetValueOrDefault((cls, method)) + 1;
                }
            }
            foreach (string method in scan.ChainedCalls)
            {
                invokedNames.Add(method);
                Bump("chained_or_indexed_calls");
            }
        }

        var touched = new HashSet<string>(named);
        touched.UnionWith(ctorUsed);
        touched.UnionWith(inferredReceiverClasses);
        foreach (var (cls, _) in mappedPairs) touched.Add(cls);
        var uniquePairs = api.UniquePairs;
        object? covMethodsGenerated = CovGet(coverageJson, "methods_generated");
        double? cppMethods = CovNumber(covMethodsGenerated);
        // Ceiling: if every overload variant of every mapped pair were
        // exercised.  A bound for orientation, not an estimate.
        long signatureCeiling = mappedPairs.Sum(p => (long)api.ByPair[p].Count);

        var report = new ReportData
        {
            Inputs = inputs,
            Classes = api.Classes.Count,
            MethodSignatures = api.Methods.Count,
            UniquePairs = uniquePairs.Count,
            DistinctNames = api.DistinctMethodNames.Count,
            CtorSignatures = api.CtorSignatures,
            ClassesWithCtor = api.CtorClasses.Count,
            InternalCtors = api.InternalHandleCtors,
            FilesScanned = scans.Count,
            Files = scans.Select(s => s.PathLabel).ToList(),
            ClassesTouched = touched.Count,
            ClassesTouchedPct = PyFloat.Pct(touched.Count, api.Classes.Count),
            ClassesNamed = named.Count,
            TouchedOnlyViaInference = touched.Except(named)
                .OrderBy(x => x, StringComparer.Ordinal).ToList(),
            TouchedClassNames = touched
                .OrderBy(x => x, StringComparer.Ordinal).ToList(),
            CtorClassesExercised = ctorUsed.Count,
            CtorClassNames = ctorUsed
                .OrderBy(x => x, StringComparer.Ordinal).ToList(),
            DistinctInvoked = invokedNames.Count,
            DistinctInvokedInApi =
                invokedNames.Intersect(api.DistinctMethodNames).Count(),
            MappedPairs = mappedPairs.Count,
            MappedPctUnique = PyFloat.Pct(mappedPairs.Count, uniquePairs.Count),
            MappedPctCpp = PyFloat.Pct(mappedPairs.Count, cppMethods),
            SignatureCeiling = signatureCeiling,
            MappedPairNames = mappedPairs
                .Select(p => $"{p.Item1}.{p.Item2}")
                .OrderBy(x => x, StringComparer.Ordinal).ToList(),
            CallReceiver = Site("receiver_calls"),
            CallMapped = Site("mapped"),
            CallUnmappedKnown = Site("unmapped_known_receiver"),
            CallUnmappedUnknown = Site("unmapped_unknown_receiver"),
            CallUnmappedAmbiguous = Site("unmapped_ambiguous_receiver"),
            CallChained = Site("chained_or_indexed_calls"),
            VariablesTyped = variablesTyped,
            AssignmentsBySource = inferenceSources
                .OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList(),
            CovClasses = CovGet(coverageJson, "classes"),
            CovMethodsTotal = CovGet(coverageJson, "methods_total"),
            CovMethodsGenerated = covMethodsGenerated,
            CovCtorsTotal = CovGet(coverageJson, "ctors_total"),
            CovCtorsGenerated = CovGet(coverageJson, "ctors_generated"),
        };
        if (coverageJson != null)
        {
            report.CoverageSubset = new JObj
            {
                { "classes", report.CovClasses },
                { "methods_total", report.CovMethodsTotal },
                { "methods_generated", report.CovMethodsGenerated },
                { "ctors_total", report.CovCtorsTotal },
                { "ctors_generated", report.CovCtorsGenerated },
            };
        }
        foreach (string module in ModulePrefixes.Concat(new[] { "other" }))
        {
            var classes = api.Classes.Where(c => ModuleOf(c) == module).ToList();
            if (classes.Count == 0) continue;
            var pairs = uniquePairs.Where(p => ModuleOf(p.Item1) == module).ToList();
            report.PerModule.Add((module, classes.Count,
                classes.Count(c => touched.Contains(c)),
                pairs.Count, pairs.Count(p => mappedPairs.Contains(p))));
        }
        report.TopUnmappedNames = Top(unmappedNames, topN);
        report.TopUnmappedInApi = Top(
            unmappedNames.Where(kv => api.DistinctMethodNames.Contains(kv.Key))
                         .ToDictionary(kv => kv.Key, kv => kv.Value), topN);
        report.TopUnmappedOnKnown = unmappedOnKnown
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, PairComparer.Instance)
            .Take(topN)
            .Select(kv => (kv.Key.Item1, kv.Key.Item2, kv.Value)).ToList();
        return report;
    }

    sealed class PairComparer : IComparer<(string, string)>
    {
        public static readonly PairComparer Instance = new();
        public int Compare((string, string) x, (string, string) y)
        {
            int c = string.CompareOrdinal(x.Item1, y.Item1);
            return c != 0 ? c : string.CompareOrdinal(x.Item2, y.Item2);
        }
    }

    static List<(string, long)> Top(Dictionary<string, long> counter, int n) =>
        counter.OrderByDescending(kv => kv.Value)
               .ThenBy(kv => kv.Key, StringComparer.Ordinal)
               .Take(n)
               .Select(kv => (kv.Key, kv.Value)).ToList();

    // -----------------------------------------------------------------------
    // Human-readable summary
    // -----------------------------------------------------------------------

    static string PctStr(double? pct) =>
        pct == null ? "None" : PyFloat.Repr(pct.Value);

    public static string HumanSummary(ReportData report)
    {
        var lines = new List<string>
        {
            "UsdWasmSharp API coverage estimate (static source scan)",
            new string('=', 57),
            $"Generated: {report.Classes} classes, " +
            $"{PyFloat.Comma(report.MethodSignatures)} C# method signatures " +
            $"(overload variants), {PyFloat.Comma(report.UniquePairs)} " +
            $"unique (class, method) pairs, " +
            $"{PyFloat.Comma(report.DistinctNames)} distinct method names",
            $"           {report.CtorSignatures} public ctor " +
            $"signatures across {report.ClassesWithCtor} classes " +
            "(counted separately, not as methods)",
        };
        if (report.CoverageSubset != null)
        {
            lines.Add(
                $"coverage.json: {PyFloat.FmtValue(report.CovMethodsGenerated, comma: true)} C++ methods " +
                $"generated of {PyFloat.FmtValue(report.CovMethodsTotal, comma: true)} total; " +
                $"{PyFloat.FmtValue(report.CovCtorsGenerated)} ctors generated of " +
                $"{PyFloat.FmtValue(report.CovCtorsTotal)} total");
        }
        lines.Add($"Scanned:   {report.FilesScanned} test source file(s)");
        lines.Add("");
        lines.Add(
            $"Classes touched:        {report.ClassesTouched} / " +
            $"{report.Classes} ({PctStr(report.ClassesTouchedPct)}%)" +
            (report.TouchedOnlyViaInference.Count > 0
                ? $"  (inference-only: {string.Join(", ", report.TouchedOnlyViaInference)})"
                : ""));
        lines.Add(
            $"Ctor classes exercised: {report.CtorClassesExercised} / " +
            $"{report.ClassesWithCtor} classes with a public ctor");
        lines.Add(
            $"Distinct invoked method names: " +
            $"{report.DistinctInvoked} " +
            $"({report.DistinctInvokedInApi} exist in " +
            "the generated API)");
        lines.Add(
            $"Mapped (class, method) pairs:  {report.MappedPairs} / " +
            $"{PyFloat.Comma(report.UniquePairs)} unique pairs " +
            $"({PctStr(report.MappedPctUnique)}%)");
        if (report.CoverageSubset != null)
        {
            lines.Add(
                "  -> lower-bound-ish estimate vs C++ methods: " +
                $"{report.MappedPairs} / " +
                $"{PyFloat.FmtValue(report.CovMethodsGenerated, comma: true)} " +
                $"({PctStr(report.MappedPctCpp)}%)" +
                "  [overloads collapse; see caveats]");
        }
        lines.Add(
            "  -> ceiling if every overload variant of mapped pairs were " +
            $"exercised: {report.SignatureCeiling} " +
            "C# signatures (a bound, not an estimate)");
        lines.Add("");
        lines.Add(
            $"Call sites: {report.CallReceiver} receiver calls " +
            $"({report.CallMapped} mapped, " +
            $"{report.CallUnmappedKnown} on a known generated receiver " +
            "but not a generated method, " +
            $"{report.CallUnmappedUnknown} unknown receiver, " +
            $"{report.CallUnmappedAmbiguous} ambiguous receiver) + " +
            $"{report.CallChained} chained/indexed (unmapped)");
        lines.Add("");
        lines.Add("Per module (classes touched / total, mapped pairs / unique):");
        foreach (var pm in report.PerModule)
        {
            lines.Add(
                $"  {pm.Module.PadRight(9)} " +
                $"{pm.ClassesTouched.ToString().PadLeft(3)}/" +
                $"{pm.ClassesTotal.ToString().PadRight(3)} classes   " +
                $"{pm.Mapped.ToString().PadLeft(4)}/" +
                $"{pm.PairsTotal.ToString().PadRight(4)} pairs");
        }
        if (report.TopUnmappedOnKnown.Count > 0)
        {
            lines.Add("");
            lines.Add("Top unmapped calls on known generated receivers " +
                      "(likely convenience partials):");
            foreach (var item in report.TopUnmappedOnKnown.Take(10))
                lines.Add($"  {item.Cls}.{item.Method} x{item.Count}");
        }
        if (report.TopUnmappedNames.Count > 0)
        {
            lines.Add("");
            lines.Add("Top unmapped invoked names (any receiver):");
            foreach (var item in report.TopUnmappedNames.Take(10))
                lines.Add($"  {item.Name} x{item.Count}");
        }
        lines.Add("");
        lines.Add("Caveats:");
        foreach (string caveat in Caveats)
            lines.Add($"  - {caveat}");
        return string.Join("\n", lines);
    }
}
