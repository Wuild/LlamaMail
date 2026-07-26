using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace LlamaMail.Views;

public partial class HelpWindow : Window
{
    public HelpWindow()
    {
        InitializeComponent();
        var assembly = Assembly.GetExecutingAssembly().GetName();
        VersionText.Text = $"Version {assembly.Version?.ToString(3) ?? "0.1.0"}";
        LicensesList.ItemsSource = LicenseEntry.All;
    }

    private void ShowShortcuts_Click(object? sender, RoutedEventArgs e) =>
        ShowPage(ShortcutsPage, ShortcutsNavigation);

    private void ShowLegal_Click(object? sender, RoutedEventArgs e) =>
        ShowPage(LegalPage, LegalNavigation);

    private void ShowLicenses_Click(object? sender, RoutedEventArgs e) =>
        ShowPage(LicensesPage, LicensesNavigation);

    private void ShowPage(Control page, Button navigation)
    {
        foreach (var candidate in new[] { ShortcutsPage, LegalPage, LicensesPage })
            candidate.IsVisible = ReferenceEquals(candidate, page);
        foreach (var candidate in new[]
                 {
                     ShortcutsNavigation,
                     LegalNavigation,
                     LicensesNavigation
                 })
            candidate.Classes.Set("active", ReferenceEquals(candidate, navigation));
    }

    private static void OpenExternal_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    private sealed record LicenseEntry(
        string Name,
        string Version,
        string License,
        string Url)
    {
        public static IReadOnlyList<LicenseEntry> All { get; } =
        [
            new(".NET", ".NET 10", "MIT",
                "https://github.com/dotnet/runtime/blob/main/LICENSE.TXT"),
            new("Avalonia UI", "12.1.0", "MIT",
                "https://licenses.nuget.org/MIT"),
            new("Avalonia Controls WebView", "12.0.1", "MIT",
                "https://licenses.nuget.org/MIT"),
            new("CommunityToolkit.Mvvm", "8.4.2", "MIT",
                "https://licenses.nuget.org/MIT"),
            new("DnsClient.NET", "1.8.0", "Apache-2.0",
                "https://licenses.nuget.org/Apache-2.0"),
            new("ktsu.CredentialCache", "1.3.19", "MIT",
                "https://github.com/ktsu-dev/CredentialCache/blob/main/LICENSE.md"),
            new("Lucide.Avalonia", "0.2.13", "MIT",
                "https://licenses.nuget.org/MIT"),
            new("MailKit", "4.17.0", "MIT",
                "https://licenses.nuget.org/MIT"),
            new("Microsoft.Data.Sqlite", "10.0.10", "MIT",
                "https://licenses.nuget.org/MIT"),
            new("SQLitePCLRaw", "3.0.4 / 3.53.3", "Apache-2.0 / Public Domain",
                "https://www.sqlite.org/copyright.html"),
            new("Velopack", "1.2.0", "MIT",
                "https://licenses.nuget.org/MIT")
        ];
    }
}
