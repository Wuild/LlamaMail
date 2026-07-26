using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace LlamaMail.RichText;

public static partial class HtmlEmailSerializer
{
    public static string ToHtml(RichTextDocument document)
    {
        var html = new StringBuilder();
        var lines = SplitLines(document.Text);
        var offset = 0;
        var activeList = RichBlockKind.Paragraph;

        foreach (var line in lines)
        {
            var kind = line.Length > 0 ? document.StyleAt(offset).BlockKind : RichBlockKind.Paragraph;
            var isList = kind is RichBlockKind.BulletItem or RichBlockKind.NumberedItem;

            if (activeList != kind && activeList is RichBlockKind.BulletItem or RichBlockKind.NumberedItem)
                html.Append(activeList == RichBlockKind.BulletItem ? "</ul>" : "</ol>");

            if (isList && activeList != kind)
                html.Append(kind == RichBlockKind.BulletItem ? "<ul>" : "<ol>");

            activeList = isList ? kind : RichBlockKind.Paragraph;
            var contentStart = offset;
            var content = line;
            if (kind == RichBlockKind.BulletItem && content.StartsWith("• ", StringComparison.Ordinal))
            {
                contentStart += 2;
                content = content[2..];
            }
            else if (kind == RichBlockKind.NumberedItem)
            {
                var match = NumberPrefixRegex().Match(content);
                if (match.Success)
                {
                    contentStart += match.Length;
                    content = content[match.Length..];
                }
            }

            var inner = SerializeInline(document, contentStart, content.Length);
            html.Append(kind switch
            {
                RichBlockKind.HeadingOne => $"<h1>{inner}</h1>",
                RichBlockKind.HeadingTwo => $"<h2>{inner}</h2>",
                RichBlockKind.Quote => $"<blockquote>{inner}</blockquote>",
                RichBlockKind.BulletItem or RichBlockKind.NumberedItem => $"<li>{inner}</li>",
                _ => $"<p>{(inner.Length == 0 ? "<br>" : inner)}</p>"
            });

            offset += line.Length + 1;
        }

        if (activeList is RichBlockKind.BulletItem or RichBlockKind.NumberedItem)
            html.Append(activeList == RichBlockKind.BulletItem ? "</ul>" : "</ol>");

        return html.ToString();
    }

    public static string ToPlainText(RichTextDocument document) => document.Text;

    private static string SerializeInline(RichTextDocument document, int start, int length)
    {
        var result = new StringBuilder();
        var cursor = start;
        var end = start + length;

        while (cursor < end)
        {
            var style = document.StyleAt(cursor);
            var runEnd = cursor + 1;
            while (runEnd < end && document.StyleAt(runEnd) == style)
                runEnd++;

            var encoded = WebUtility.HtmlEncode(document.Text[cursor..runEnd]);
            if (style.Bold)
                encoded = $"<strong>{encoded}</strong>";
            if (style.Italic)
                encoded = $"<em>{encoded}</em>";
            if (style.Underline)
                encoded = $"<u>{encoded}</u>";
            if (style.Strikethrough)
                encoded = $"<s>{encoded}</s>";
            if (!string.IsNullOrWhiteSpace(style.Link))
            {
                var href = WebUtility.HtmlEncode(style.Link);
                encoded = $"<a href=\"{href}\">{encoded}</a>";
            }

            result.Append(encoded);
            cursor = runEnd;
        }

        return result.ToString();
    }

    private static string[] SplitLines(string value) => value.Split('\n');

    [GeneratedRegex(@"^\d+\.\s")]
    private static partial Regex NumberPrefixRegex();
}
