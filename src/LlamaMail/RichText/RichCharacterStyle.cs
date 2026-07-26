namespace LlamaMail.RichText;

public readonly record struct RichCharacterStyle(
    bool Bold = false,
    bool Italic = false,
    bool Underline = false,
    bool Strikethrough = false,
    double FontScale = 1,
    string? Link = null,
    RichBlockKind BlockKind = RichBlockKind.Paragraph)
{
    public static RichCharacterStyle Default => new();
}
