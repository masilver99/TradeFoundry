#:package SkiaSharp@3.119.4

// Regenerates TradeFoundry's private-app and tray icons from one definition.
//
//   dotnet run scripts/generate-icons.cs
//
// The mark is the public journal's favicon (a rising line on a rounded square, see
// PublicJournal/Contracts/PublicationAssets.cs) recolored with the private app's gold accent,
// so the public site (green) and the private app (gold) are easy to tell apart in tabs and the
// tray. The tray also has status variants:
//   update    - a blue dot: an update is available
//   updating  - a blue arc spinning in the same corner (frames 0-7, cycled by the tray)
//   starting  - the mark in muted gray: the server is not ready yet
//   backup    - a green dot with a downward arrow: a backup is running

using SkiaSharp;

var root = FindRepositoryRoot();

const string Gold = "#d29922";     // --tf-gold, the private app's accent
const string Ink = "#0d1117";      // --tf-bg
const string Blue = "#58a6ff";     // --tf-blue
const string Green = "#3fb950";    // --tf-green
const string Muted = "#8b949e";    // --tf-muted

const int SpinnerFrames = 8;
int[] appSizes = [16, 20, 24, 32, 40, 48, 64, 256];
// Tray-only icons never need the 256 px frame.
int[] traySizes = [16, 20, 24, 32, 40, 48, 64];

var assets = Path.Combine(root, "DesktopShell", "Assets");
var icons = new List<(string Path, Variant Variant, int Frame, int[] Sizes)>
{
    (Path.Combine(root, "wwwroot", "favicon.ico"), Variant.Normal, 0, appSizes),
    (Path.Combine(assets, "TradeFoundry-update.ico"), Variant.Update, 0, appSizes),
    (Path.Combine(assets, "TradeFoundry-starting.ico"), Variant.Starting, 0, traySizes),
    (Path.Combine(assets, "TradeFoundry-backup.ico"), Variant.Backup, 0, traySizes),
};
for (var frame = 0; frame < SpinnerFrames; frame++)
{
    icons.Add((Path.Combine(assets, $"TradeFoundry-updating-{frame}.ico"), Variant.Updating, frame, traySizes));
}

var svgPath = Path.Combine(root, "wwwroot", "favicon.svg");
File.WriteAllText(svgPath, Svg());
Console.WriteLine($"wrote {Path.GetRelativePath(root, svgPath)}");

foreach (var icon in icons)
{
    Directory.CreateDirectory(Path.GetDirectoryName(icon.Path)!);
    File.WriteAllBytes(icon.Path, Ico(icon.Variant, icon.Frame, icon.Sizes));
    Console.WriteLine($"wrote {Path.GetRelativePath(root, icon.Path)}");
}

// Optional: preview PNGs for review, e.g. `dotnet run scripts/generate-icons.cs -- --preview out`.
if (args is ["--preview", var previewDirectory])
{
    Directory.CreateDirectory(previewDirectory);
    foreach (var icon in icons)
    {
        foreach (var size in new[] { 16, 24, 32, 64, 256 })
        {
            File.WriteAllBytes(Path.Combine(previewDirectory, $"{Path.GetFileNameWithoutExtension(icon.Path)}-{size}.png"), Png(icon.Variant, icon.Frame, size));
        }
    }
}

static string Svg() =>
    $"""
    <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="14" fill="{Gold}"/><polyline points="12,44 25,31 35,38 52,18" fill="none" stroke="{Ink}" stroke-width="6" stroke-linecap="round" stroke-linejoin="round"/></svg>

    """;

// Same geometry as the SVG, drawn natively at each size so small icons stay crisp.
static SKBitmap Render(Variant variant, int frame, int size)
{
    var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Unpremul));
    using var canvas = new SKCanvas(bitmap);
    canvas.Clear(SKColors.Transparent);
    canvas.Scale(size / 64f);

    var tile = variant == Variant.Starting ? Muted : Gold;
    using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = SKColor.Parse(tile) };
    canvas.DrawRoundRect(new SKRect(0, 0, 64, 64), 14, 14, fill);

    using var line = new SKPaint
    {
        IsAntialias = true,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = 6,
        StrokeCap = SKStrokeCap.Round,
        StrokeJoin = SKStrokeJoin.Round,
        Color = SKColor.Parse(Ink)
    };
    using var path = new SKPath();
    path.MoveTo(12, 44);
    path.LineTo(25, 31);
    path.LineTo(35, 38);
    path.LineTo(52, 18);
    canvas.DrawPath(path, line);

    // Every badge sits on an ink disc in the top-right corner so it stands off the tile.
    if (variant is Variant.Update or Variant.Updating or Variant.Backup)
    {
        using var ring = new SKPaint { IsAntialias = true, Color = SKColor.Parse(Ink) };
        canvas.DrawCircle(50, 14, 14, ring);
    }

    switch (variant)
    {
        case Variant.Update:
        {
            using var dot = new SKPaint { IsAntialias = true, Color = SKColor.Parse(Blue) };
            canvas.DrawCircle(50, 14, 10.5f, dot);
            break;
        }
        case Variant.Updating:
        {
            // A 270-degree arc; each frame turns it a further 360/SpinnerFrames degrees clockwise.
            using var arc = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 4.5f,
                StrokeCap = SKStrokeCap.Round,
                Color = SKColor.Parse(Blue)
            };
            canvas.DrawArc(new SKRect(50 - 8, 14 - 8, 50 + 8, 14 + 8), -90 + frame * (360f / SpinnerFrames), 270, false, arc);
            break;
        }
        case Variant.Backup:
        {
            using var dot = new SKPaint { IsAntialias = true, Color = SKColor.Parse(Green) };
            canvas.DrawCircle(50, 14, 10.5f, dot);
            using var arrow = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round,
                Color = SKColor.Parse(Ink)
            };
            using var glyph = new SKPath();
            glyph.MoveTo(50, 7.5f);
            glyph.LineTo(50, 20);
            glyph.MoveTo(45, 15.5f);
            glyph.LineTo(50, 20.5f);
            glyph.LineTo(55, 15.5f);
            canvas.DrawPath(glyph, arrow);
            break;
        }
    }

    canvas.Flush();
    return bitmap;
}

static byte[] Png(Variant variant, int frame, int size)
{
    using var bitmap = Render(variant, frame, size);
    using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
    return data.ToArray();
}

// ICO with 32-bit DIB frames for small sizes and a PNG frame at 256 px, which every consumer
// (Windows shell, the resource compiler, Inno Setup, Avalonia) accepts.
static byte[] Ico(Variant variant, int frame, int[] sizes)
{
    var frames = sizes.Select(size => size >= 256 ? Png(variant, frame, size) : Dib(variant, frame, size)).ToArray();
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write((ushort)0);
    writer.Write((ushort)1);
    writer.Write((ushort)sizes.Length);

    var offset = 6 + 16 * sizes.Length;
    for (var i = 0; i < sizes.Length; i++)
    {
        writer.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
        writer.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write(frames[i].Length);
        writer.Write(offset);
        offset += frames[i].Length;
    }

    foreach (var image in frames)
    {
        writer.Write(image);
    }

    return stream.ToArray();
}

static byte[] Dib(Variant variant, int frame, int size)
{
    using var bitmap = Render(variant, frame, size);
    var maskStride = ((size + 31) / 32) * 4;
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);

    // BITMAPINFOHEADER; the height counts the XOR (color) and AND (mask) bitmaps together.
    writer.Write(40);
    writer.Write(size);
    writer.Write(size * 2);
    writer.Write((ushort)1);
    writer.Write((ushort)32);
    writer.Write(0);
    writer.Write(size * size * 4 + maskStride * size);
    writer.Write(0);
    writer.Write(0);
    writer.Write(0);
    writer.Write(0);

    for (var y = size - 1; y >= 0; y--)
    {
        for (var x = 0; x < size; x++)
        {
            var pixel = bitmap.GetPixel(x, y);
            writer.Write(pixel.Blue);
            writer.Write(pixel.Green);
            writer.Write(pixel.Red);
            writer.Write(pixel.Alpha);
        }
    }

    // All-zero AND mask: transparency comes from the alpha channel.
    writer.Write(new byte[maskStride * size]);
    return stream.ToArray();
}

static string FindRepositoryRoot()
{
    for (var directory = new DirectoryInfo(Environment.CurrentDirectory); directory is not null; directory = directory.Parent)
    {
        if (File.Exists(Path.Combine(directory.FullName, "TradeFoundry.csproj")))
        {
            return directory.FullName;
        }
    }

    throw new InvalidOperationException("Run this from inside the TradeFoundry repository.");
}

enum Variant
{
    Normal,
    Update,
    Updating,
    Starting,
    Backup
}
