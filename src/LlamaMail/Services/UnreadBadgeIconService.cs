using Avalonia.Controls;
using Avalonia.Platform;
#if WINDOWS
using System.Runtime.InteropServices;
#else
using SkiaSharp;
#endif

namespace LlamaMail.Services;

/// <summary>
/// Produces native Windows icons with a compact unread-count badge. Generated
/// icon bytes are cached so ordinary UI refreshes do not continually redraw
/// taskbar and notification-area assets.
/// </summary>
#if WINDOWS
public sealed class UnreadBadgeIconService
{
    private readonly Dictionary<(string Asset, string Label), byte[]> _cache = [];

    public WindowIcon Create(string assetPath, int unreadCount)
    {
        var label = unreadCount switch
        {
            <= 0 => "",
            > 99 => "99+",
            _ => unreadCount.ToString()
        };
        var bytes = _cache.GetValueOrDefault((assetPath, label));
        if (bytes is null)
        {
            bytes = CreateIconBytes(assetPath, label);
            _cache[(assetPath, label)] = bytes;
        }

        return new WindowIcon(new MemoryStream(bytes, writable: false));
    }

    private static byte[] CreateIconBytes(string assetPath, string label)
    {
        using var asset = AssetLoader.Open(
            new Uri($"avares://LlamaMail{assetPath}"));
        if (label.Length == 0)
        {
            using var copy = new MemoryStream();
            asset.CopyTo(copy);
            return copy.ToArray();
        }

        using var sourceIcon = new System.Drawing.Icon(asset, 32, 32);
        using var bitmap = sourceIcon.ToBitmap();
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode =
                System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.TextRenderingHint =
                System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            const float diameter = 19f;
            var bounds = new System.Drawing.RectangleF(
                bitmap.Width - diameter,
                bitmap.Height - diameter,
                diameter,
                diameter);
            using var badgeBrush =
                new System.Drawing.SolidBrush(
                    System.Drawing.Color.FromArgb(255, 225, 48, 67));
            graphics.FillEllipse(badgeBrush, bounds);

            var fontSize = label.Length switch
            {
                1 => 11f,
                2 => 9f,
                _ => 7f
            };
            using var font = new System.Drawing.Font(
                "Segoe UI",
                fontSize,
                System.Drawing.FontStyle.Bold,
                System.Drawing.GraphicsUnit.Pixel);
            using var textBrush =
                new System.Drawing.SolidBrush(System.Drawing.Color.White);
            using var format = new System.Drawing.StringFormat
            {
                Alignment = System.Drawing.StringAlignment.Center,
                LineAlignment = System.Drawing.StringAlignment.Center
            };
            graphics.DrawString(label, font, textBrush, bounds, format);
        }

        var iconHandle = bitmap.GetHicon();
        try
        {
            using var icon = System.Drawing.Icon.FromHandle(iconHandle);
            using var output = new MemoryStream();
            icon.Save(output);
            return output.ToArray();
        }
        finally
        {
            DestroyIcon(iconHandle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint iconHandle);
}
#else
public sealed class UnreadBadgeIconService
{
    public WindowIcon Create(string assetPath, int unreadCount)
    {
        using var asset = AssetLoader.Open(
            new Uri($"avares://LlamaMail{assetPath}"));
        if (unreadCount <= 0)
            return new WindowIcon(asset);

        using var source = SKBitmap.Decode(asset);
        if (source is null)
        {
            asset.Position = 0;
            return new WindowIcon(asset);
        }

        using var bitmap = new SKBitmap(
            source.Width,
            source.Height,
            SKColorType.Bgra8888,
            SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.DrawBitmap(source, 0, 0);

        var label = unreadCount > 99
            ? "99+"
            : unreadCount.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        var diameter = Math.Max(14f, Math.Min(bitmap.Width, bitmap.Height) * 0.58f);
        var center = new SKPoint(
            bitmap.Width - diameter / 2f,
            bitmap.Height - diameter / 2f);
        using var badgePaint = new SKPaint
        {
            Color = new SKColor(225, 48, 67),
            IsAntialias = true,
            Style = SKPaintStyle.Fill
        };
        canvas.DrawCircle(center, diameter / 2f, badgePaint);

        using var font = new SKFont(
            SKTypeface.FromFamilyName(
                null,
                SKFontStyleWeight.Bold,
                SKFontStyleWidth.Normal,
                SKFontStyleSlant.Upright),
            label.Length switch
            {
                1 => diameter * 0.58f,
                2 => diameter * 0.48f,
                _ => diameter * 0.36f
            });
        using var textPaint = new SKPaint
        {
            Color = SKColors.White,
            IsAntialias = true
        };
        var textWidth = font.MeasureText(label, textPaint);
        var metrics = font.Metrics;
        var baseline = center.Y - (metrics.Ascent + metrics.Descent) / 2f;
        canvas.DrawText(
            label,
            center.X - textWidth / 2f,
            baseline,
            SKTextAlign.Left,
            font,
            textPaint);

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return new WindowIcon(
            new MemoryStream(encoded.ToArray(), writable: false));
    }
}
#endif
