namespace LlamaMail.Models;

public sealed record RecipientSuggestion(
    string Email,
    string? DisplayName,
    string Source)
{
    public string DisplayLabel =>
        string.IsNullOrWhiteSpace(DisplayName) ? Email : DisplayName;

    public string Initials
    {
        get
        {
            var source = string.IsNullOrWhiteSpace(DisplayName) ? Email : DisplayName;
            var parts = source.Split(
                [' ', '.', '-', '_', '@'],
                StringSplitOptions.RemoveEmptyEntries);
            return string.Concat(parts.Take(2).Select(part => char.ToUpperInvariant(part[0])));
        }
    }
}
