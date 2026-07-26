using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.ComponentModel;
using LlamaMail.Models;

namespace LlamaMail.Views;

public partial class NewContactWindow : Window
{
    public NewContactWindow()
    {
        InitializeComponent();
        DataContext = this;
        EnsureEntry(EmailEntries);
        EnsureEntry(PhoneEntries);
        EnsureEntry(AddressEntries);
        EnsureEntry(WebsiteEntries);
    }

    public NewContactWindow(Contact contact) : this()
    {
        Title = "Edit contact";
        HeadingText.Text = "Edit contact";
        DescriptionText.Text = "Save changes to the contact's address book.";
        SubmitButton.Content = "Save changes";
        FullNameBox.Text = contact.FullName;
        OrganizationBox.Text = contact.Organization;
        TitleBox.Text = contact.Title;
        NoteBox.Text = contact.Note;
        ReplaceEntries(EmailEntries, contact.Emails, contact.Email);
        ReplaceEntries(PhoneEntries, contact.Phones, contact.Phone);
        ReplaceEntries(AddressEntries, contact.Addresses);
        ReplaceEntries(WebsiteEntries, contact.Websites);
    }

    public ObservableCollection<ContactFieldEntry> EmailEntries { get; } = [];
    public ObservableCollection<ContactFieldEntry> PhoneEntries { get; } = [];
    public ObservableCollection<ContactFieldEntry> AddressEntries { get; } = [];
    public ObservableCollection<ContactFieldEntry> WebsiteEntries { get; } = [];

    public string FullName => FullNameBox.Text?.Trim() ?? "";
    public IReadOnlyList<string> Emails => Values(EmailEntries);
    public IReadOnlyList<string> Phones => Values(PhoneEntries);
    public IReadOnlyList<string> Addresses => Values(AddressEntries);
    public IReadOnlyList<string> Websites => Values(WebsiteEntries);
    public string Email => Emails.FirstOrDefault() ?? "";
    public string? Phone => Phones.FirstOrDefault();
    public string? Organization => NullIfEmpty(OrganizationBox.Text);
    public string? ContactTitle => NullIfEmpty(TitleBox.Text);
    public string? Note => NullIfEmpty(NoteBox.Text);

    private void AddEmail_Click(object? sender, RoutedEventArgs e) =>
        EmailEntries.Add(new ContactFieldEntry());

    private void AddPhone_Click(object? sender, RoutedEventArgs e) =>
        PhoneEntries.Add(new ContactFieldEntry());

    private void AddAddress_Click(object? sender, RoutedEventArgs e) =>
        AddressEntries.Add(new ContactFieldEntry());

    private void AddWebsite_Click(object? sender, RoutedEventArgs e) =>
        WebsiteEntries.Add(new ContactFieldEntry());

    private void RemoveEmail_Click(object? sender, RoutedEventArgs e) =>
        RemoveEntry(EmailEntries, sender);

    private void RemovePhone_Click(object? sender, RoutedEventArgs e) =>
        RemoveEntry(PhoneEntries, sender);

    private void RemoveAddress_Click(object? sender, RoutedEventArgs e) =>
        RemoveEntry(AddressEntries, sender);

    private void RemoveWebsite_Click(object? sender, RoutedEventArgs e) =>
        RemoveEntry(WebsiteEntries, sender);

    private void Add_Click(object? sender, RoutedEventArgs e)
    {
        var invalidEmail = EmailEntries.FirstOrDefault(entry =>
            !string.IsNullOrWhiteSpace(entry.Value) &&
            !entry.Value.Contains('@'));
        if (Emails.Count == 0 || invalidEmail is not null)
        {
            ValidationToast.ShowFor(
                Emails.Count == 0
                    ? "Add at least one email address."
                    : $"“{invalidEmail!.Value.Trim()}” is not a valid email address.",
                EmailList);
            return;
        }

        Close(true);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    private static void RemoveEntry(
        ObservableCollection<ContactFieldEntry> entries,
        object? sender)
    {
        if (sender is Control { DataContext: ContactFieldEntry entry })
            entries.Remove(entry);
        EnsureEntry(entries);
    }

    private static void EnsureEntry(ObservableCollection<ContactFieldEntry> entries)
    {
        if (entries.Count == 0)
            entries.Add(new ContactFieldEntry());
    }

    private static void ReplaceEntries(
        ObservableCollection<ContactFieldEntry> entries,
        IReadOnlyList<string>? values,
        string? fallback = null)
    {
        entries.Clear();
        foreach (var value in new[] { fallback }
                     .Concat(values ?? [])
                     .Where(value => !string.IsNullOrWhiteSpace(value))
                     .Select(value => value!.Trim())
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            entries.Add(new ContactFieldEntry(value));
        }
        EnsureEntry(entries);
    }

    private static IReadOnlyList<string> Values(
        IEnumerable<ContactFieldEntry> entries) =>
        entries
            .Select(entry => entry.Value.Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed partial class ContactFieldEntry : ObservableObject
{
    public ContactFieldEntry(string value = "")
    {
        _value = value;
    }

    [ObservableProperty]
    private string _value;
}
