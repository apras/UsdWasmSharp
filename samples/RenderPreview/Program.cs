// RenderPreview: imaging モジュールでシーンを抽出し、ホスト側で
// CPU ラスタライズして PNG に描くサンプル。
//
// UsdWasmSharp.Imaging は「Hydra が抽出し、ホストが描く」ための API
// で、WASM の中では描画しない (HdStorm は GL が必要なため対象外)。
// このサンプルは抽出データだけで最小のレンダラが組めることの実演で、
// 実運用では Unity や Silk.NET 等のホスト側レンダラに渡す想定。
//
// 使い方:
//   RenderPreview --wasm native/usd_imaging.wasm \
//                 --scene samples/RenderPreview/scene.usdc \
//                 --out samples/work/render-preview.png
using System.IO.Compression;
using System.Text;
using UsdWasmSharp.Imaging;

string? Opt(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

string wasm = Opt("--wasm")
    ?? Environment.GetEnvironmentVariable("USD_WASM_SHARP_IMAGING_WASM_PATH")
    ?? "native/usd_imaging.wasm";
string scenePath = Opt("--scene") ?? "samples/RenderPreview/scene.usdc";
string outPath = Opt("--out") ?? "samples/work/render-preview.png";
string? cache = Opt("--cache");

Console.WriteLine("== RenderPreview ==");
ExtractedScene scene;
try
{
    ImagingRuntime.Initialize(new ImagingOptions
    {
        WasmPath = wasm,
        ModuleCachePath = cache,
    });
    scene = ImagingStage.Open(scenePath).Extract();
}
finally
{
    ImagingRuntime.Shutdown();
}

Console.WriteLine($"meshes: {scene.Meshes.Count}, " +
                  $"materials: {scene.Materials.Count}, " +
                  $"cameras: {scene.Cameras.Count}, " +
                  $"lights: {scene.Lights.Count}");
foreach (var m in scene.Meshes)
    Console.WriteLine($"  {m.Path}: points={m.Points.Length}, " +
                      $"faces={m.FaceVertexCounts.Length}, " +
                      $"material={m.MaterialPath}");
foreach (var u in scene.Unsupported)
    Console.WriteLine($"  unsupported: {u.Path} ({u.TypeName}): {u.Reason}");
if (scene.Cameras.Count == 0)
    throw new InvalidOperationException("シーンにカメラがありません");

// ---------------------------------------------------------- CPU 描画
// 抽出済みバッファだけを使う: ワールド変換 -> カメラ変換 -> 投影、
// 面法線でのフラットシェーディング、拡散色は UsdPreviewSurface。
const int W = 480, H = 360;
var fb = new byte[W * H * 3];
var zb = new float[W * H];
Array.Fill(zb, float.MaxValue);
for (int i = 0; i < fb.Length; i++) fb[i] = 24;  // 背景色

static double[] Mul(double[] v, double[] m)  // 行ベクトル x 行優先行列
{
    var o = new double[4];
    for (int j = 0; j < 4; j++)
        o[j] = v[0] * m[j] + v[1] * m[4 + j] + v[2] * m[8 + j] +
               v[3] * m[12 + j];
    return o;
}

static double[] Invert(double[] m)
{
    var a = new double[4, 8];
    for (int r = 0; r < 4; r++)
    {
        for (int c = 0; c < 4; c++) a[r, c] = m[r * 4 + c];
        a[r, 4 + r] = 1;
    }
    for (int c = 0; c < 4; c++)
    {
        int piv = c;
        for (int r = c + 1; r < 4; r++)
            if (Math.Abs(a[r, c]) > Math.Abs(a[piv, c])) piv = r;
        for (int j = 0; j < 8; j++) (a[c, j], a[piv, j]) = (a[piv, j], a[c, j]);
        double d = a[c, c];
        for (int j = 0; j < 8; j++) a[c, j] /= d;
        for (int r = 0; r < 4; r++)
        {
            if (r == c) continue;
            double f = a[r, c];
            for (int j = 0; j < 8; j++) a[r, j] -= f * a[c, j];
        }
    }
    var inv = new double[16];
    for (int r = 0; r < 4; r++)
        for (int c = 0; c < 4; c++) inv[r * 4 + c] = a[r, 4 + c];
    return inv;
}

var cam = scene.Cameras[0];
double[] view = Invert(cam.WorldTransform);
double[] proj = cam.Projection;
double[] lightDir = { 0.4, 0.8, 0.45 };
double ll = Math.Sqrt(lightDir.Sum(x => x * x));
lightDir = lightDir.Select(x => x / ll).ToArray();

foreach (var mesh in scene.Meshes)
{
    double[] diffuse = scene.FindMaterial(mesh.MaterialPath)
        ?.PreviewSurface()?.DiffuseColor ?? new[] { 0.8, 0.8, 0.8 };
    // ワールド空間の頂点
    var wp = new double[mesh.Points.Length * 3];
    for (int k = 0; k < mesh.Points.Length; k++)
    {
        var p = mesh.Points[k];
        var w = Mul(new[] { (double)p.X, p.Y, p.Z, 1.0 },
                    mesh.WorldTransform);
        wp[3 * k] = w[0]; wp[3 * k + 1] = w[1]; wp[3 * k + 2] = w[2];
    }
    int cursor = 0;
    foreach (int cnt in mesh.FaceVertexCounts)
    {
        // 多角形は扇形に三角形分割する
        for (int t = 1; t + 1 < cnt; t++)
        {
            int[] tri = { mesh.FaceVertexIndices[cursor],
                          mesh.FaceVertexIndices[cursor + t],
                          mesh.FaceVertexIndices[cursor + t + 1] };
            var clip = new double[3][];
            var wpos = new double[3][];
            bool behind = false;
            for (int vi = 0; vi < 3; vi++)
            {
                int pi = tri[vi] * 3;
                wpos[vi] = new[] { wp[pi], wp[pi + 1], wp[pi + 2] };
                var c = Mul(Mul(new[] { wp[pi], wp[pi + 1], wp[pi + 2], 1.0 },
                                view), proj);
                if (c[3] <= 0) behind = true;
                clip[vi] = c;
            }
            if (behind) continue;
            var scr = new double[3][];
            for (int vi = 0; vi < 3; vi++)
            {
                double iw = 1.0 / clip[vi][3];
                scr[vi] = new[]
                {
                    (clip[vi][0] * iw * 0.5 + 0.5) * W,
                    (1.0 - (clip[vi][1] * iw * 0.5 + 0.5)) * H,
                    clip[vi][2] * iw
                };
            }
            var e1 = new[] { wpos[1][0] - wpos[0][0], wpos[1][1] - wpos[0][1],
                             wpos[1][2] - wpos[0][2] };
            var e2 = new[] { wpos[2][0] - wpos[0][0], wpos[2][1] - wpos[0][1],
                             wpos[2][2] - wpos[0][2] };
            var n = new[]
            {
                e1[1] * e2[2] - e1[2] * e2[1],
                e1[2] * e2[0] - e1[0] * e2[2],
                e1[0] * e2[1] - e1[1] * e2[0]
            };
            double nl = Math.Sqrt(n.Sum(x => x * x));
            if (nl == 0) continue;
            double shade = 0.25 + 0.75 * Math.Abs(
                (n[0] * lightDir[0] + n[1] * lightDir[1] +
                 n[2] * lightDir[2]) / nl);
            int x0 = Math.Max(0, (int)Math.Floor(scr.Min(p => p[0])));
            int x1 = Math.Min(W - 1, (int)Math.Ceiling(scr.Max(p => p[0])));
            int y0 = Math.Max(0, (int)Math.Floor(scr.Min(p => p[1])));
            int y1 = Math.Min(H - 1, (int)Math.Ceiling(scr.Max(p => p[1])));
            double area = (scr[1][1] - scr[2][1]) * (scr[0][0] - scr[2][0])
                        + (scr[2][0] - scr[1][0]) * (scr[0][1] - scr[2][1]);
            if (area == 0) continue;
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                double w0 = ((scr[1][1] - scr[2][1]) * (x - scr[2][0])
                           + (scr[2][0] - scr[1][0]) * (y - scr[2][1])) / area;
                double w1 = ((scr[2][1] - scr[0][1]) * (x - scr[2][0])
                           + (scr[0][0] - scr[2][0]) * (y - scr[2][1])) / area;
                double w2 = 1 - w0 - w1;
                if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                double z = w0 * scr[0][2] + w1 * scr[1][2] + w2 * scr[2][2];
                int pix = y * W + x;
                if (z >= zb[pix]) continue;
                zb[pix] = (float)z;
                for (int ch = 0; ch < 3; ch++)
                    fb[pix * 3 + ch] = (byte)Math.Clamp(
                        diffuse[ch] * shade * 255, 0, 255);
            }
        }
        cursor += cnt;
    }
}

Directory.CreateDirectory(Path.GetDirectoryName(
    Path.GetFullPath(outPath))!);
Png.Write(outPath, W, H, fb);
int lit = zb.Count(z => z != float.MaxValue);
Console.WriteLine($"render: wrote {outPath}, {lit} pixels covered");
Console.WriteLine("PASS RenderPreview");
return 0;

/// <summary>依存パッケージなしの最小 PNG ライタ (RGB8, 非インターレース)。</summary>
internal static class Png
{
    internal static void Write(string path, int w, int h, byte[] rgb)
    {
        using var fs = File.Create(path);
        fs.Write(new byte[]
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A
        });
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, w);
        WriteBE(ihdr, 4, h);
        ihdr[8] = 8;   // bit depth
        ihdr[9] = 2;   // color type RGB
        Chunk(fs, "IHDR", ihdr);

        // スキャンラインごとにフィルタ種別 0 を付けて zlib 圧縮する。
        var raw = new byte[(w * 3 + 1) * h];
        for (int y = 0; y < h; y++)
            Array.Copy(rgb, y * w * 3, raw, y * (w * 3 + 1) + 1, w * 3);
        using var ms = new MemoryStream();
        using (var zl = new ZLibStream(ms, CompressionLevel.Optimal,
                                        leaveOpen: true))
            zl.Write(raw, 0, raw.Length);
        Chunk(fs, "IDAT", ms.ToArray());
        Chunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void WriteBE(byte[] buf, int off, int value)
    {
        buf[off] = (byte)(value >> 24);
        buf[off + 1] = (byte)(value >> 16);
        buf[off + 2] = (byte)(value >> 8);
        buf[off + 3] = (byte)value;
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteBE(len, 0, data.Length);
        s.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        var crcData = new byte[typeBytes.Length + data.Length];
        typeBytes.CopyTo(crcData, 0);
        data.CopyTo(crcData, typeBytes.Length);
        var crc = new byte[4];
        WriteBE(crc, 0, (int)Crc32(crcData));
        s.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return crc ^ 0xFFFFFFFF;
    }
}
