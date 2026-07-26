using Avalonia.Controls;
using Avalonia.Platform;
using LlamaMail.Models;
using System.Diagnostics;

namespace LlamaMail.Services;

/// <summary>
/// Prints mail through the platform printer dialog and GDI print pipeline.
/// It intentionally does not involve the embedded browser.
/// </summary>
#if WINDOWS
public static class NativeMailPrintService
{
    public static bool Print(Window owner, MailMessage message, string? body)
    {
        using var document = new System.Drawing.Printing.PrintDocument
        {
            DocumentName = SanitizeDocumentName(message.SubjectDisplay)
        };
        document.DefaultPageSettings.Margins =
            new System.Drawing.Printing.Margins(70, 70, 65, 65);

        var text = NormalizeBody(body);
        var offset = 0;
        var pageNumber = 0;
        document.PrintPage += (_, args) =>
        {
            if (args.Graphics is null)
                return;
            pageNumber++;
            DrawPage(args, message, text, ref offset, pageNumber);
            args.HasMorePages = offset < text.Length;
        };

        using var dialog = new System.Windows.Forms.PrintDialog
        {
            Document = document,
            AllowCurrentPage = false,
            AllowSelection = false,
            AllowSomePages = false,
            AllowPrintToFile = true,
            UseEXDialog = true
        };
        var handle = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        var result = handle == IntPtr.Zero
            ? dialog.ShowDialog()
            : dialog.ShowDialog(new Win32Window(handle));
        if (result != System.Windows.Forms.DialogResult.OK)
            return false;
        document.Print();
        return true;
    }

    private static void DrawPage(
        System.Drawing.Printing.PrintPageEventArgs args,
        MailMessage message,
        string body,
        ref int offset,
        int pageNumber)
    {
        var graphics = args.Graphics!;
        var bounds = args.MarginBounds;
        using var subjectFont = new System.Drawing.Font(
            "Segoe UI", 17, System.Drawing.FontStyle.Bold);
        using var labelFont = new System.Drawing.Font(
            "Segoe UI", 9, System.Drawing.FontStyle.Bold);
        using var metadataFont = new System.Drawing.Font(
            "Segoe UI", 9, System.Drawing.FontStyle.Regular);
        using var bodyFont = new System.Drawing.Font(
            "Segoe UI", 10.5f, System.Drawing.FontStyle.Regular);
        using var pageFont = new System.Drawing.Font(
            "Segoe UI", 8, System.Drawing.FontStyle.Regular);
        using var linePen = new System.Drawing.Pen(
            System.Drawing.Color.FromArgb(190, 197, 207));
        using var format = new System.Drawing.StringFormat(
            System.Drawing.StringFormat.GenericTypographic)
        {
            FormatFlags = System.Drawing.StringFormatFlags.LineLimit
        };

        var y = (float)bounds.Top;
        if (pageNumber == 1)
        {
            var subjectRect = new System.Drawing.RectangleF(
                bounds.Left, y, bounds.Width, 90);
            var subjectSize = graphics.MeasureString(
                message.SubjectDisplay, subjectFont, subjectRect.Size, format);
            graphics.DrawString(
                message.SubjectDisplay,
                subjectFont,
                System.Drawing.Brushes.Black,
                subjectRect,
                format);
            y += Math.Max(subjectFont.GetHeight(graphics), subjectSize.Height) + 12;
            y = DrawMetadataLine(
                graphics, bounds, y, "From", message.FromAddress ?? message.SenderDisplay,
                labelFont, metadataFont, format);
            y = DrawMetadataLine(
                graphics, bounds, y, "To", message.ToAddress ?? "",
                labelFont, metadataFont, format);
            y = DrawMetadataLine(
                graphics, bounds, y, "Date", message.ReceivedDisplay,
                labelFont, metadataFont, format);
            y += 8;
            graphics.DrawLine(linePen, bounds.Left, y, bounds.Right, y);
            y += 16;
        }
        else
        {
            graphics.DrawString(
                message.SubjectDisplay,
                labelFont,
                System.Drawing.Brushes.DimGray,
                new System.Drawing.RectangleF(bounds.Left, y, bounds.Width, 22),
                format);
            y += 28;
        }

        var footerHeight = 24f;
        var bodyHeight = Math.Max(1, bounds.Bottom - y - footerHeight);
        var remaining = offset < body.Length ? body[offset..] : "";
        graphics.MeasureString(
            remaining,
            bodyFont,
            new System.Drawing.SizeF(bounds.Width, bodyHeight),
            format,
            out var charactersFitted,
            out _);
        if (charactersFitted <= 0 && remaining.Length > 0)
            charactersFitted = Math.Min(remaining.Length, 1);
        if (charactersFitted > 0)
        {
            graphics.DrawString(
                remaining[..charactersFitted],
                bodyFont,
                System.Drawing.Brushes.Black,
                new System.Drawing.RectangleF(bounds.Left, y, bounds.Width, bodyHeight),
                format);
            offset += charactersFitted;
        }

        var pageText = $"LlamaMail  ·  Page {pageNumber}";
        graphics.DrawString(
            pageText,
            pageFont,
            System.Drawing.Brushes.Gray,
            new System.Drawing.PointF(bounds.Left, bounds.Bottom - pageFont.GetHeight(graphics)));
    }

    private static float DrawMetadataLine(
        System.Drawing.Graphics graphics,
        System.Drawing.Rectangle bounds,
        float y,
        string label,
        string value,
        System.Drawing.Font labelFont,
        System.Drawing.Font valueFont,
        System.Drawing.StringFormat format)
    {
        const float labelWidth = 48;
        graphics.DrawString(
            label,
            labelFont,
            System.Drawing.Brushes.Black,
            new System.Drawing.RectangleF(bounds.Left, y, labelWidth, 40),
            format);
        var valueRect = new System.Drawing.RectangleF(
            bounds.Left + labelWidth, y, bounds.Width - labelWidth, 45);
        var size = graphics.MeasureString(value, valueFont, valueRect.Size, format);
        graphics.DrawString(value, valueFont, System.Drawing.Brushes.Black, valueRect, format);
        return y + Math.Max(valueFont.GetHeight(graphics), size.Height) + 3;
    }

    private static string NormalizeBody(string? body)
    {
        var value = (body ?? "(This message has no printable text.)")
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        return value.Replace("\n", Environment.NewLine, StringComparison.Ordinal);
    }

    private static string SanitizeDocumentName(string value)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars())
            value = value.Replace(invalid, '_');
        return string.IsNullOrWhiteSpace(value) ? "Email" : value;
    }

    private sealed class Win32Window(IntPtr handle) : System.Windows.Forms.IWin32Window
    {
        public IntPtr Handle { get; } = handle;
    }
}
#else
public static class NativeMailPrintService
{
    public static bool Print(Window owner, MailMessage message, string? body)
    {
        var fileName = string.Concat(
            message.SubjectDisplay
                .Select(character =>
                    Path.GetInvalidFileNameChars().Contains(character)
                        ? '_'
                        : character));
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = "Email";
        var directory = Path.Combine(
            Path.GetTempPath(),
            "LlamaMail",
            "Print");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(
            directory,
            $"{fileName}-{Guid.NewGuid():N}.txt");
        File.WriteAllText(
            path,
            $"{message.SubjectDisplay}{Environment.NewLine}" +
            $"From: {message.FromAddress ?? message.SenderDisplay}{Environment.NewLine}" +
            $"To: {message.ToAddress}{Environment.NewLine}" +
            $"Date: {message.ReceivedDisplay}{Environment.NewLine}" +
            $"{Environment.NewLine}{body}");
        Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true
        });
        return true;
    }
}
#endif
