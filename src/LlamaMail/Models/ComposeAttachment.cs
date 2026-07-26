namespace LlamaMail.Models;

public sealed record ComposeAttachment(
    string Path,
    string FileName,
    string ContentType,
    long Size)
{
    public string SizeDisplay => Size switch
    {
        >= 1_073_741_824 => $"{Size / 1_073_741_824d:0.##} GB",
        >= 1_048_576 => $"{Size / 1_048_576d:0.##} MB",
        >= 1024 => $"{Size / 1024d:0.#} KB",
        _ => $"{Size} B"
    };

    public string TypeDisplay =>
        string.IsNullOrWhiteSpace(ContentType)
            ? "File"
            : ContentType;
}
