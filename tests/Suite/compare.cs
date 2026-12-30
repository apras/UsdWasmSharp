// Compare canonical observations: C# (WASM) vs Python pxr oracle.
//
// Numeric comparison uses abs/rel tolerance 1e-6 (float32 rounding in
// schema attributes); structure, strings, bools and counts must match
// exactly. Exit nonzero on any mismatch.
//
// File-based C# port of compare.py (`dotnet run compare.cs ...`);
// behaviour and output are identical to the Python original.

using System.Globalization;
using System.Text;
using System.Text.Json;

if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("usage: compare.cs --cs CS --py PY [--py-verify PY_VERIFY] [--asset-py ASSET_PY]");
    return 0;
}

string? csPath = null, pyPath = null, pyVerifyPath = null, assetPyPath = null;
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
            Console.Error.WriteLine($"compare.cs: error: argument {a}: expected one argument");
            Environment.Exit(2);
        }
        return args[++i];
    }
    switch (a)
    {
        case "--cs": csPath = Next(); break;
        case "--py": pyPath = Next(); break;
        case "--py-verify": pyVerifyPath = Next(); break;
        case "--asset-py": assetPyPath = Next(); break;
        default:
            Console.Error.WriteLine($"compare.cs: error: unrecognized argument: {args[i]}");
            return 2;
    }
}
if (csPath == null || pyPath == null)
{
    Console.Error.WriteLine("usage: compare.cs --cs CS --py PY [--py-verify PY_VERIFY] [--asset-py ASSET_PY]");
    Console.Error.WriteLine("compare.cs: error: the following arguments are required:" +
        (csPath == null ? " --cs" : "") + (pyPath == null ? " --py" : ""));
    return 2;
}

var cmp = new Comparer();
using var csDoc = JsonDocument.Parse(File.ReadAllText(csPath));
using var pyDoc = JsonDocument.Parse(File.ReadAllText(pyPath));
JsonElement cs = csDoc.RootElement, py = pyDoc.RootElement;

foreach (string key in new[] { "existing", "values", "schemas", "sdf", "composition", "time", "relationships" })
{
    if (!Json.Has(cs, key))
        cmp.Mismatches.Add($"{key}: missing in cs results");
    else if (!Json.Has(py, key))
        cmp.Mismatches.Add($"{key}: missing in py results");
    else
        cmp.Compare(key, Json.Get(cs, key), Json.Get(py, key));
}

// Round-trip: equivalent authoring on both sides.
JsonElement csRt = Json.GetOrObject(cs, "roundtrip"), pyRt = Json.GetOrObject(py, "roundtrip");
foreach (string key in new[] { "authored", "usda", "usdc" })
    cmp.Compare($"roundtrip.{key}", Json.Get(csRt, key), Json.Get(pyRt, key));
// C# reading Python-authored files vs Python's authored observation.
cmp.Compare("roundtrip.pythonAuthoredUsda",
            Json.Get(csRt, "pythonAuthoredUsda"), Json.Get(pyRt, "authored"));
cmp.Compare("roundtrip.pythonAuthoredUsdc",
            Json.Get(csRt, "pythonAuthoredUsdc"), Json.Get(pyRt, "authored"));
// C# USDA-string round-trip vs its own authored observation.
cmp.Compare("roundtrip.usdaString",
            Json.Get(csRt, "usdaString"), Json.Get(csRt, "authored"));

if (pyVerifyPath != null)
{
    using var verifyDoc = JsonDocument.Parse(File.ReadAllText(pyVerifyPath));
    JsonElement verify = verifyDoc.RootElement;
    JsonElement authored = Json.GetOrObject(verify, "csharpAuthored");
    cmp.Compare("verify.csharpAuthored.usda",
                Json.Get(authored, "usda"), Json.Get(csRt, "authored"));
    cmp.Compare("verify.csharpAuthored.usdc",
                Json.Get(authored, "usdc"), Json.Get(csRt, "authored"));
    cmp.Compare("verify.csharpRandom",
                Json.Get(verify, "csharpRandom"), Json.Get(cs, "random"));
}

if (assetPyPath != null)
{
    using var assetDoc = JsonDocument.Parse(File.ReadAllText(assetPyPath));
    cmp.Compare("assets", Json.Get(cs, "assets"), assetDoc.RootElement);
}

Console.WriteLine($"differential leaf comparisons: {cmp.Leaves}");
if (cmp.Skipped > 0)
    Console.WriteLine($"known oracle divergences skipped: {cmp.Skipped} " +
        "(.mtlx-bearing asset aggregates; pxr wheel has " +
        "no usdMtlx - see MTLX_ORACLE_SKIPS)");
if (cmp.Mismatches.Count > 0)
{
    Console.WriteLine($"MISMATCHES: {cmp.Mismatches.Count}");
    foreach (string m in cmp.Mismatches.Take(100))
        Console.WriteLine("  " + m);
    if (cmp.Mismatches.Count > 100)
        Console.WriteLine($"  ... and {cmp.Mismatches.Count - 100} more");
    return 1;
}
Console.WriteLine("differential: ALL MATCH");
return 0;


/// <summary>JSON helpers mirroring Python dict access semantics.</summary>
static class Json
{
    public static readonly JsonElement Missing = default;

    public static bool Has(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (JsonProperty p in obj.EnumerateObject())
            if (p.Name == key) return true;
        return false;
    }

    /// <summary>obj[key], or Missing (Python's dict.get -> None).</summary>
    public static JsonElement Get(JsonElement obj, string key)
    {
        if (obj.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty p in obj.EnumerateObject())
                if (p.Name == key) return p.Value;
        return Missing;
    }

    /// <summary>obj.get(key, {}) restricted to objects.</summary>
    public static JsonElement GetOrObject(JsonElement obj, string key)
    {
        JsonElement v = Get(obj, key);
        return v.ValueKind == JsonValueKind.Object ? v : Missing;
    }

    public static bool IsBool(JsonElement v) =>
        v.ValueKind is JsonValueKind.True or JsonValueKind.False;

    public static bool IsNumber(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number;

    /// <summary>True if the JSON number token is an integer literal that
    /// Python's json module would parse as int (arbitrary precision).</summary>
    public static bool IsIntToken(JsonElement v)
    {
        string raw = v.GetRawText();
        return raw.IndexOfAny(new[] { '.', 'e', 'E' }) < 0;
    }

    public static double AsDouble(JsonElement v)
    {
        if (IsIntToken(v) && v.TryGetInt64(out long l)) return l;
        return v.GetDouble();
    }
}

/// <summary>Python-compatible repr() / float formatting for messages.</summary>
static class Py
{
    public static string Repr(JsonElement v)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                return "None";
            case JsonValueKind.True: return "True";
            case JsonValueKind.False: return "False";
            case JsonValueKind.Number:
                if (Json.IsIntToken(v))
                {
                    if (v.TryGetInt64(out long l))
                        return l.ToString(CultureInfo.InvariantCulture);
                    return v.GetRawText();
                }
                return FloatRepr(Json.AsDouble(v));
            case JsonValueKind.String:
                return StrRepr(v.GetString()!);
            case JsonValueKind.Array:
            {
                var sb = new StringBuilder("[");
                bool first = true;
                foreach (JsonElement item in v.EnumerateArray())
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    sb.Append(Repr(item));
                }
                return sb.Append(']').ToString();
            }
            case JsonValueKind.Object:
            {
                var sb = new StringBuilder("{");
                bool first = true;
                foreach (JsonProperty p in v.EnumerateObject())
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    sb.Append(StrRepr(p.Name)).Append(": ").Append(Repr(p.Value));
                }
                return sb.Append('}').ToString();
            }
            default:
                return v.GetRawText();
        }
    }

    public static string StrRepr(string s)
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
                sb.Append(c <= 0xff
                    ? $"\\x{(int)c:x2}"
                    : $"\\u{(int)c:x4}");
            else sb.Append(c);
        }
        return sb.Append(quote).ToString();
    }

    /// <summary>CPython repr() of a float: shortest round-trip digits,
    /// fixed notation unless the decimal exponent is &lt; -4 or &gt;= 16,
    /// always with a fractional part in fixed notation.</summary>
    public static string FloatRepr(double d)
    {
        if (double.IsNaN(d)) return "nan";
        if (double.IsPositiveInfinity(d)) return "inf";
        if (double.IsNegativeInfinity(d)) return "-inf";
        if (d == 0.0) return double.IsNegative(d) ? "-0.0" : "0.0";

        string sign = d < 0 ? "-" : "";
        string r = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        // Parse the shortest-round-trip form into digits + decpt, where
        // value = 0.<digits> * 10^decpt.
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
        // Shortest-round-trip digits have no trailing zeros (positional
        // zeros from a fixed-format rendering are not significant).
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

    /// <summary>Python math.isclose(a, b, rel_tol=1e-6, abs_tol=1e-6).</summary>
    public static bool IsClose(double a, double b)
    {
        if (a == b) return true;  // covers equal infinities
        if (double.IsNaN(a) || double.IsNaN(b) ||
            double.IsInfinity(a) || double.IsInfinity(b)) return false;
        double diff = Math.Abs(a - b);
        return diff <= Math.Max(1e-6 * Math.Max(Math.Abs(a), Math.Abs(b)), 1e-6);
    }
}

sealed class Comparer
{
    public readonly List<string> Mismatches = new();
    public long Leaves;
    public long Skipped;

    // Known oracle divergence: the usd-core wheel used as the pxr
    // oracle ships WITHOUT usdMtlx, so it cannot translate .mtlx
    // files. The module (MaterialX support on) does translate them,
    // so for the test assets that contain .mtlx content (the chess
    // set's materials; the museum's MaterialX exhibit) the oracle
    // legitimately sees fewer prims. Whole-stage aggregates of those
    // assets (prim counts, type histograms, first-paths order,
    // reference counts, attribute aggregates, flatten exports)
    // therefore differ by construction and are skipped here;
    // per-prim observations of the assets still compare. The
    // module's MaterialX behaviour itself is covered by the
    // materialx-* areas of the C# suite (MaterialX.cs).
    static readonly string[] MtlxOracleAssets = { "usdwg-chess-set", "usd-museum" };
    static readonly string[] MtlxOracleAggregates =
        { "primCount", "typeHistogram", "firstPaths", "attrStats", "flatten" };
    static readonly HashSet<string> MtlxOracleSkips = BuildSkips();

    static HashSet<string> BuildSkips()
    {
        var set = new HashSet<string>();
        foreach (string a in MtlxOracleAssets)
        {
            foreach (string k in MtlxOracleAggregates)
                set.Add($"assets.{a}.{k}");
            set.Add($"assets.{a}.compositionCounts.references");
        }
        return set;
    }

    public void Compare(string path, JsonElement cs, JsonElement py)
    {
        if (MtlxOracleSkips.Contains(path))
        {
            Skipped++;
            return;
        }
        if (Json.IsBool(cs) || Json.IsBool(py))
        {
            Leaves++;
            bool equal = Json.IsBool(cs) && Json.IsBool(py) &&
                         cs.GetBoolean() == py.GetBoolean();
            if (!equal)
                Mismatches.Add($"{path}: cs={Py.Repr(cs)} py={Py.Repr(py)}");
            return;
        }
        if (Json.IsNumber(cs) && Json.IsNumber(py))
        {
            Leaves++;
            if (!Py.IsClose(Json.AsDouble(cs), Json.AsDouble(py)))
                Mismatches.Add($"{path}: cs={Py.Repr(cs)} py={Py.Repr(py)}");
            return;
        }
        if (cs.ValueKind == JsonValueKind.Object && py.ValueKind == JsonValueKind.Object)
        {
            var keys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty p in cs.EnumerateObject()) keys.Add(p.Name);
            foreach (JsonProperty p in py.EnumerateObject()) keys.Add(p.Name);
            foreach (string key in keys)
            {
                if (!Json.Has(cs, key))
                    Mismatches.Add($"{path}.{key}: missing in cs");
                else if (!Json.Has(py, key))
                    Mismatches.Add($"{path}.{key}: missing in py");
                else
                    Compare($"{path}.{key}", Json.Get(cs, key), Json.Get(py, key));
            }
            return;
        }
        if (cs.ValueKind == JsonValueKind.Array && py.ValueKind == JsonValueKind.Array)
        {
            int csLen = cs.GetArrayLength(), pyLen = py.GetArrayLength();
            if (csLen != pyLen)
            {
                Mismatches.Add($"{path}: length cs={csLen} py={pyLen}");
                return;
            }
            int i = 0;
            foreach ((JsonElement a, JsonElement b) in cs.EnumerateArray().Zip(py.EnumerateArray()))
                Compare($"{path}[{i++}]", a, b);
            return;
        }
        Leaves++;
        if (!LooseEquals(cs, py))
            Mismatches.Add($"{path}: cs={Py.Repr(cs)} py={Py.Repr(py)}");
    }

    /// <summary>Python == for the leaf fall-through: strings, None and
    /// cross-type pairs (which are simply unequal).</summary>
    static bool LooseEquals(JsonElement cs, JsonElement py)
    {
        if (cs.ValueKind != py.ValueKind)
        {
            // Python None vs a missing key (both surface as None there).
            bool csNone = cs.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
            bool pyNone = py.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
            return csNone && pyNone;
        }
        return cs.ValueKind switch
        {
            JsonValueKind.String => cs.GetString() == py.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => true,
            _ => false,  // mismatched containers/numbers handled above
        };
    }
}
