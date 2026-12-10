using System.Buffers.Binary;
using SkiaSharp;

// Renders assets/icon/mlogpad.svg (64x64 viewBox) with SkiaSharp and writes the PNG, ICO and ICNS files.
// Usage: dotnet run --project tools/IconGen [-- <output dir>]   (default: assets/icon under the repo root)

var outDir = args.Length > 0 ? args[0] : Path.Combine(FindRepoRoot(), "assets", "icon");
Directory.CreateDirectory(outDir);

int[] pngSizes = [16, 24, 32, 48, 64, 128, 256, 512, 1024];
var pngs = new Dictionary<int, byte[]>();
foreach (var size in pngSizes)
{
    pngs[size] = Render(size);
    File.WriteAllBytes(Path.Combine(outDir, $"mlogpad-{size}.png"), pngs[size]);
}

int[] icoSizes = [16, 24, 32, 48, 64, 256];
File.WriteAllBytes(Path.Combine(outDir, "mlogpad.ico"), BuildIco(icoSizes.Select(s => (s, pngs[s])).ToList()));

(string Type, int Size)[] icnsEntries =
    [("icp4", 16), ("icp5", 32), ("icp6", 64), ("ic07", 128), ("ic08", 256), ("ic09", 512), ("ic10", 1024)];
File.WriteAllBytes(Path.Combine(outDir, "mlogpad.icns"), BuildIcns(icnsEntries.Select(e => (e.Type, pngs[e.Size])).ToList()));

Console.WriteLine($"Wrote {pngSizes.Length} PNGs, mlogpad.ico and mlogpad.icns to {outDir}");
return 0;

static byte[] Render(int size)
{
    var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
    using var surface = SKSurface.Create(info);
    var canvas = surface.Canvas;
    canvas.Clear(SKColors.Transparent);
    canvas.Scale(size / 64f);

    using (var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = SKColor.Parse("#24135F") })
        canvas.DrawRoundRect(new SKRect(4, 4, 60, 60), 14, 14, fill);

    var white = SKColors.White;
    var faded = SKColors.White.WithAlpha((byte)Math.Round(0.55 * 255));
    var magenta = SKColor.Parse("#D0006F");
    var cyan = SKColor.Parse("#2DCCD3");

    Line(canvas, 14, 17, 42, 17, white);
    Line(canvas, 14, 26, 30, 26, faded);
    Line(canvas, 14, 35, 26, 35, magenta);
    Line(canvas, 14, 44, 22, 44, faded);
    using (var ring = Stroke(cyan))
        canvas.DrawCircle(40, 37, 8.5f, ring);
    Line(canvas, 46.5f, 43.5f, 52, 49, cyan);

    canvas.Flush();
    using var image = surface.Snapshot();
    using var data = image.Encode(SKEncodedImageFormat.Png, 100);
    return data.ToArray();
}

static SKPaint Stroke(SKColor color) => new()
{
    IsAntialias = true,
    Style = SKPaintStyle.Stroke,
    StrokeWidth = 4,
    StrokeCap = SKStrokeCap.Round,
    Color = color,
};

static void Line(SKCanvas canvas, float x1, float y1, float x2, float y2, SKColor color)
{
    using var paint = Stroke(color);
    canvas.DrawLine(x1, y1, x2, y2, paint);
}

// ICO: ICONDIR (6 bytes) + n * ICONDIRENTRY (16 bytes) + PNG payloads. All little-endian. 256 is stored as 0.
static byte[] BuildIco(List<(int Size, byte[] Png)> images)
{
    using var ms = new MemoryStream();
    using var w = new BinaryWriter(ms);
    w.Write((ushort)0);              // reserved
    w.Write((ushort)1);              // type: icon
    w.Write((ushort)images.Count);
    var offset = 6 + 16 * images.Count;
    foreach (var (size, png) in images)
    {
        w.Write((byte)(size >= 256 ? 0 : size)); // width
        w.Write((byte)(size >= 256 ? 0 : size)); // height
        w.Write((byte)0);            // colour count (no palette)
        w.Write((byte)0);            // reserved
        w.Write((ushort)1);          // colour planes
        w.Write((ushort)32);         // bits per pixel
        w.Write((uint)png.Length);
        w.Write((uint)offset);
        offset += png.Length;
    }
    foreach (var (_, png) in images)
        w.Write(png);
    w.Flush();
    return ms.ToArray();
}

// ICNS: 'icns' + total length (big-endian), then per entry: OSType + entry length (incl. 8-byte header) + PNG.
static byte[] BuildIcns(List<(string Type, byte[] Png)> entries)
{
    var total = 8 + entries.Sum(e => 8 + e.Png.Length);
    var buf = new byte[total];
    var pos = 0;
    WriteHeader("icns", total);
    foreach (var (type, png) in entries)
    {
        WriteHeader(type, 8 + png.Length);
        png.CopyTo(buf, pos);
        pos += png.Length;
    }
    return buf;

    void WriteHeader(string type, int length)
    {
        for (var i = 0; i < 4; i++) buf[pos + i] = (byte)type[i];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(pos + 4), (uint)length);
        pos += 8;
    }
}

static string FindRepoRoot()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "MLogPad.slnx")))
            return dir.FullName;
    throw new InvalidOperationException("Cannot find the repository root (MLogPad.slnx); pass the output directory.");
}
