using System.Globalization;
using ImageMagick;
using ImageMagick.Drawing;
using TradeFoundry.Services.Ai;

namespace TradeFoundry.Services.Social;

/// <summary>
/// Draws the daily summary card shared to social media: the day's result, its counts, and the running result after
/// each trade. Drawn with Magick.NET, like the trade chart, so it needs no browser.
/// </summary>
public static class SocialCardRenderer
{
    public const int Width = 1280;
    public const int Height = 720;

    private static readonly MagickColor Background = new("#0d1117");
    private static readonly MagickColor GridColor = new("#30363d");
    private static readonly MagickColor Ink = new("#c9d1d9");
    private static readonly MagickColor Muted = new("#8b949e");
    private static readonly MagickColor Up = new("#3fb950");
    private static readonly MagickColor Down = new("#f85149");
    private static readonly MagickColor Gold = new("#d29922");
    private static readonly MagickColor Blue = new("#58a6ff");

    /// <param name="Title">Such as "Thursday, December 4, 2026".</param>
    /// <param name="Headline">The day's result as shared, such as "+2.6R".</param>
    /// <param name="Stats">Short facts under the headline, such as "4 trades", "3W / 1L".</param>
    /// <param name="Results">Each trade's result in the shared units, in trading order.</param>
    /// <param name="Format">Formats a running result for the axis.</param>
    public sealed record DayCard(string Title, string Headline, int Tone, IReadOnlyList<string> Stats, IReadOnlyList<decimal> Results,
        Func<decimal, string> Format, string Footer = "");

    public static byte[] RenderDay(DayCard card)
    {
        using var image = new MagickImage(Background, Width, Height);
        const double left = 72, right = 48, top = 230, bottom = 64;
        var running = new List<decimal> { 0m };
        foreach (var result in card.Results) running.Add(running[^1] + result);
        var low = (double)running.Min();
        var high = (double)running.Max();
        if (high - low < 1e-9) { high += 1; low -= 1; }
        var pad = (high - low) * 0.08;
        low -= pad;
        high += pad;
        var plotWidth = Width - left - right;
        var plotHeight = Height - top - bottom;
        double X(int index) => left + (running.Count == 1 ? 0 : index * plotWidth / (running.Count - 1));
        double Y(double value) => top + (high - value) / (high - low) * plotHeight;

        var draw = new Drawables();
        draw.StrokeColor(GridColor).StrokeWidth(1).Line(left, Y(0), Width - right, Y(0));
        draw.StrokeColor(Blue).StrokeWidth(3).FillColor(MagickColors.Transparent)
            .Polyline(running.Select((value, index) => new PointD(X(index), Y((double)value))).ToArray());
        for (var i = 1; i < running.Count; i++)
        {
            var color = card.Results[i - 1] > 0 ? Up : card.Results[i - 1] < 0 ? Down : Gold;
            draw.StrokeColor(MagickColors.White).StrokeWidth(1.5).FillColor(color).Circle(X(i), Y((double)running[i]), X(i) + 8, Y((double)running[i]));
        }
        draw.Draw(image);

        if (TradeChartImageRenderer.Font is { } font)
        {
            try
            {
                var text = new Drawables().Font(font).StrokeColor(MagickColors.Transparent);
                text.FontPointSize(22).FillColor(Muted).Text(left, 64, card.Title);
                text.FontPointSize(64).FillColor(card.Tone > 0 ? Up : card.Tone < 0 ? Down : Gold).Text(left, 144, card.Headline);
                text.FontPointSize(22).FillColor(Ink).Text(left, 192, string.Join("   ·   ", card.Stats));
                text.FontPointSize(13).FillColor(Muted).TextAlignment(TextAlignment.Right).Text(Width - right, Y(0) - 6, "0").TextAlignment(TextAlignment.Left);
                text.FontPointSize(13).FillColor(Muted).Text(left, Height - 28, "Running result after each trade");
                if (!string.IsNullOrWhiteSpace(card.Footer))
                    text.FontPointSize(13).FillColor(Muted).TextAlignment(TextAlignment.Right).Text(Width - right, Height - 28, card.Footer).TextAlignment(TextAlignment.Left);
                for (var i = 1; i < running.Count; i++)
                    text.FontPointSize(13).FillColor(Ink).TextAlignment(TextAlignment.Center)
                        .Text(X(i), Y((double)running[i]) + (card.Results[i - 1] >= 0 ? -16 : 28), card.Format(running[i])).TextAlignment(TextAlignment.Left);
                text.Draw(image);
            }
            catch (MagickException)
            {
            }
        }

        image.Format = MagickFormat.Png;
        return image.ToByteArray();
    }

    /// <summary>
    /// Returns an image no larger than <paramref name="maxBytes"/>: the original when it fits, otherwise a JPEG at the
    /// highest quality that fits (Bluesky caps images at about 1 MB).
    /// </summary>
    public static (byte[] Content, string ContentType) Fit(byte[] content, string contentType, int maxBytes)
    {
        if (content.Length <= maxBytes) return (content, contentType);
        using var image = new MagickImage(content);
        image.Format = MagickFormat.Jpeg;
        foreach (var quality in new uint[] { 92, 85, 75, 65, 55 })
        {
            image.Quality = quality;
            var bytes = image.ToByteArray();
            if (bytes.Length <= maxBytes) return (bytes, "image/jpeg");
        }
        image.Resize(new Percentage(70));
        image.Quality = 70;
        var smaller = image.ToByteArray();
        if (smaller.Length <= maxBytes) return (smaller, "image/jpeg");
        throw new InvalidOperationException("The image is too large for this platform even after compression.");
    }

    public static string Signed(decimal value, string format) => (value > 0 ? "+" : "") + value.ToString(format, CultureInfo.InvariantCulture);
}
