using System.Text;

namespace LlamaMail.RichText;

public sealed class RichTextDocument
{
    private readonly StringBuilder _text = new();
    private readonly List<RichCharacterStyle> _styles = [];

    public event EventHandler? Changed;

    public int Length => _text.Length;

    public string Text => _text.ToString();

    public RichCharacterStyle StyleAt(int index)
    {
        if (_styles.Count == 0)
            return RichCharacterStyle.Default;

        return _styles[Math.Clamp(index, 0, _styles.Count - 1)];
    }

    public IReadOnlyList<RichCharacterStyle> Styles => _styles;

    public void SetText(string text, RichCharacterStyle? style = null)
    {
        _text.Clear();
        _text.Append(NormalizeLineEndings(text));
        _styles.Clear();
        _styles.AddRange(Enumerable.Repeat(style ?? RichCharacterStyle.Default, _text.Length));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Replace(int start, int length, string replacement, RichCharacterStyle insertionStyle)
    {
        start = Math.Clamp(start, 0, Length);
        length = Math.Clamp(length, 0, Length - start);
        replacement = NormalizeLineEndings(replacement);

        _text.Remove(start, length);
        _text.Insert(start, replacement);
        _styles.RemoveRange(start, length);
        _styles.InsertRange(start, Enumerable.Repeat(insertionStyle, replacement.Length));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyStyle(int start, int length, Func<RichCharacterStyle, RichCharacterStyle> transform)
    {
        start = Math.Clamp(start, 0, Length);
        length = Math.Clamp(length, 0, Length - start);

        for (var index = start; index < start + length; index++)
            _styles[index] = transform(_styles[index]);

        if (length > 0)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    public (int Start, int Length) ParagraphRangeAt(int index)
    {
        index = Math.Clamp(index, 0, Length);
        var value = Text;
        var start = index == 0 ? 0 : value.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        var end = value.IndexOf('\n', index);
        if (end < 0)
            end = value.Length;
        return (start, end - start);
    }

    public RichTextSnapshot CreateSnapshot() => new(Text, [.. _styles]);

    public void Restore(RichTextSnapshot snapshot)
    {
        _text.Clear();
        _text.Append(snapshot.Text);
        _styles.Clear();
        _styles.AddRange(snapshot.Styles);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string NormalizeLineEndings(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}
