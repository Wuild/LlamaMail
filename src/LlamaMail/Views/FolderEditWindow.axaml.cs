using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using LlamaMail.Models;
using Lucide.Avalonia;

namespace LlamaMail.Views;

public partial class FolderEditWindow : Window
{
    private string _color = "";

    public FolderEditWindow()
    {
        InitializeComponent();
    }

    public FolderEditWindow(MailFolder folder) : this()
    {
        DisplayNameBox.Text = folder.CustomName ?? folder.Name;
        _color = folder.Color ?? "";
        SelectedColorText.Text = ColorLabel(_color);

        var normalizedType = folder.Type?.ToLowerInvariant() ?? "";
        FolderTypeBox.SelectedIndex = normalizedType switch
        {
            "inbox" => 1,
            "sent" => 2,
            "drafts" => 3,
            "archive" => 4,
            "junk" or "spam" => 5,
            "trash" or "deleted" => 6,
            _ => 0
        };
        UpdatePreview();
    }

    public string? CustomName =>
        string.IsNullOrWhiteSpace(DisplayNameBox.Text) ? null : DisplayNameBox.Text.Trim();

    public string? FolderType =>
        FolderTypeBox.SelectedItem is ComboBoxItem { Tag: string value } && value.Length > 0 ? value : null;

    public string? FolderColor => string.IsNullOrWhiteSpace(_color) ? null : _color;

    private void FolderType_SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        PreviewIcon.Kind = FolderType switch
        {
            "inbox" => LucideIconKind.Inbox,
            "sent" => LucideIconKind.Send,
            "drafts" => LucideIconKind.FileText,
            "archive" => LucideIconKind.Archive,
            "junk" => LucideIconKind.ShieldAlert,
            "trash" => LucideIconKind.Trash2,
            _ => LucideIconKind.Folder
        };
        PreviewIcon.Foreground = new SolidColorBrush(Color.Parse(FolderColor switch
        {
            "sky" => "#58A6E7", "emerald" => "#45C58A", "amber" => "#E6AD42",
            "rose" => "#E96A7A", "violet" => "#A87BE8", "cyan" => "#48C6D3",
            "lime" => "#92C94D", "indigo" => "#7587E8", "slate" => "#94A3B8",
            _ => "#CAD2DE"
        }));
    }

    private void Color_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string color })
            return;
        _color = color;
        SelectedColorText.Text = ColorLabel(color);
        UpdatePreview();
    }

    private static string ColorLabel(string color) =>
        string.IsNullOrWhiteSpace(color) ? "Default color" : $"{char.ToUpperInvariant(color[0])}{color[1..]}";

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
    private void Save_Click(object? sender, RoutedEventArgs e) => Close(true);
}
