namespace LlamaMail.RichText;

public sealed record RichTextSnapshot(string Text, IReadOnlyList<RichCharacterStyle> Styles);
