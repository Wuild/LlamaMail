using System.Globalization;
using Avalonia;

namespace LlamaMail.Services;

public static class LocalizationService
{
    private static readonly CultureInfo SystemCulture = CultureInfo.CurrentCulture;
    private static readonly CultureInfo SystemUiCulture = CultureInfo.CurrentUICulture;

    private static readonly IReadOnlyDictionary<string, string> English =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Loc.Application"] = "Application",
            ["Loc.Appearance"] = "Appearance",
            ["Loc.RemoteContent"] = "Remote content",
            ["Loc.Legal"] = "Legal",
            ["Loc.Developer"] = "Developer",
            ["Loc.Accounts"] = "ACCOUNTS",
            ["Loc.AddAccount"] = "Add account",
            ["Loc.Updates"] = "Updates",
            ["Loc.AutoUpdate"] = "Auto update",
            ["Loc.AutoUpdateDescription"] = "Download, install, and restart automatically during startup.",
            ["Loc.CheckForUpdates"] = "Check for updates",
            ["Loc.General"] = "General",
            ["Loc.Language"] = "Language",
            ["Loc.SystemDefault"] = "System default",
            ["Loc.EnglishUnitedStates"] = "English (United States)",
            ["Loc.Swedish"] = "Svenska",
            ["Loc.MinimizeToTray"] = "Minimize to tray",
            ["Loc.MinimizeToTrayDescription"] = "Keep LlamaMail running in the background.",
            ["Loc.StartOnLogin"] = "Start on login",
            ["Loc.StartOnLoginDescription"] = "Start LlamaMail automatically when you sign in.",
            ["Loc.ShowUnreadInTitlebar"] = "Show unread in titlebar",
            ["Loc.ShowUnreadInTitlebarDescription"] = "Include unread count in the window title.",
            ["Loc.SpellCheck"] = "Spell check",
            ["Loc.SpellCheckDescription"] = "Check spelling while composing.",
            ["Loc.NotificationSound"] = "Notification sound",
            ["Loc.NotificationSoundDescription"] = "Play a sound for new mail.",
            ["Loc.Theme"] = "Theme",
            ["Loc.Light"] = "Light",
            ["Loc.Dark"] = "Dark",
            ["Loc.System"] = "System",
            ["Loc.MailView"] = "Mail view",
            ["Loc.TopTable"] = "Top table",
            ["Loc.SideList"] = "Side list",
            ["Loc.SplitMailView"] = "Split mail view",
            ["Loc.SplitMailViewDescription"] = "Show the message list and selected email together when space allows.",
            ["Loc.BlockRemoteContent"] = "Block remote content",
            ["Loc.BlockRemoteContentDescription"] = "Block external images until allowed.",
            ["Loc.Add"] = "Add",
            ["Loc.LegalDescription"] = "Privacy policy and terms are available from the Help menu.",
            ["Loc.DeveloperMode"] = "Developer mode",
            ["Loc.DeveloperModeDescription"] = "Enable diagnostics and test controls.",
            ["Loc.TestTools"] = "Test tools",
            ["Loc.Compose"] = "Compose",
            ["Loc.SearchMail"] = "Search mail",
            ["Loc.SearchContacts"] = "Search contacts",
            ["Loc.LoadingMessage"] = "Loading message…",
            ["Loc.FolderEmpty"] = "This folder is empty",
            ["Loc.Mail"] = "Mail",
            ["Loc.Contacts"] = "Contacts",
            ["Loc.Calendar"] = "Calendar",
            ["Loc.Settings"] = "Settings"
        };

    private static readonly IReadOnlyDictionary<string, string> Swedish =
        new Dictionary<string, string>(English, StringComparer.Ordinal)
        {
            ["Loc.Application"] = "Program",
            ["Loc.Appearance"] = "Utseende",
            ["Loc.RemoteContent"] = "Fjärrinnehåll",
            ["Loc.Legal"] = "Juridik",
            ["Loc.Developer"] = "Utvecklare",
            ["Loc.Accounts"] = "KONTON",
            ["Loc.AddAccount"] = "Lägg till konto",
            ["Loc.Updates"] = "Uppdateringar",
            ["Loc.AutoUpdate"] = "Automatisk uppdatering",
            ["Loc.AutoUpdateDescription"] = "Hämta, installera och starta om automatiskt vid uppstart.",
            ["Loc.CheckForUpdates"] = "Sök efter uppdateringar",
            ["Loc.General"] = "Allmänt",
            ["Loc.Language"] = "Språk",
            ["Loc.SystemDefault"] = "Systemets standard",
            ["Loc.EnglishUnitedStates"] = "Engelska (USA)",
            ["Loc.Swedish"] = "Svenska",
            ["Loc.MinimizeToTray"] = "Minimera till aktivitetsfältet",
            ["Loc.MinimizeToTrayDescription"] = "Låt LlamaMail fortsätta köras i bakgrunden.",
            ["Loc.StartOnLogin"] = "Starta vid inloggning",
            ["Loc.StartOnLoginDescription"] = "Starta LlamaMail automatiskt när du loggar in.",
            ["Loc.ShowUnreadInTitlebar"] = "Visa olästa i namnlisten",
            ["Loc.ShowUnreadInTitlebarDescription"] = "Visa antalet olästa meddelanden i fönstrets titel.",
            ["Loc.SpellCheck"] = "Stavningskontroll",
            ["Loc.SpellCheckDescription"] = "Kontrollera stavningen när du skriver.",
            ["Loc.NotificationSound"] = "Notifikationsljud",
            ["Loc.NotificationSoundDescription"] = "Spela ett ljud för ny e-post.",
            ["Loc.Theme"] = "Tema",
            ["Loc.Light"] = "Ljust",
            ["Loc.Dark"] = "Mörkt",
            ["Loc.System"] = "System",
            ["Loc.MailView"] = "E-postvy",
            ["Loc.TopTable"] = "Tabell överst",
            ["Loc.SideList"] = "Lista vid sidan",
            ["Loc.SplitMailView"] = "Delad e-postvy",
            ["Loc.SplitMailViewDescription"] = "Visa meddelandelistan och vald e-post tillsammans när utrymmet räcker.",
            ["Loc.BlockRemoteContent"] = "Blockera fjärrinnehåll",
            ["Loc.BlockRemoteContentDescription"] = "Blockera externa bilder tills de tillåts.",
            ["Loc.Add"] = "Lägg till",
            ["Loc.LegalDescription"] = "Integritetspolicy och villkor finns i hjälpmenyn.",
            ["Loc.DeveloperMode"] = "Utvecklarläge",
            ["Loc.DeveloperModeDescription"] = "Aktivera diagnostik och testkontroller.",
            ["Loc.TestTools"] = "Testverktyg",
            ["Loc.Compose"] = "Skriv",
            ["Loc.SearchMail"] = "Sök e-post",
            ["Loc.SearchContacts"] = "Sök kontakter",
            ["Loc.LoadingMessage"] = "Läser in meddelandet…",
            ["Loc.FolderEmpty"] = "Den här mappen är tom",
            ["Loc.Mail"] = "E-post",
            ["Loc.Contacts"] = "Kontakter",
            ["Loc.Calendar"] = "Kalender",
            ["Loc.Settings"] = "Inställningar"
        };

    public static CultureInfo Apply(string? language)
    {
        var useSystem = string.IsNullOrWhiteSpace(language) ||
                        language.Equals("system", StringComparison.OrdinalIgnoreCase);
        var culture = useSystem
            ? SystemCulture
            : CultureInfo.GetCultureInfo(language!);
        var uiCulture = useSystem ? SystemUiCulture : culture;

        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = uiCulture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = uiCulture;

        var translations = uiCulture.TwoLetterISOLanguageName.Equals(
            "sv",
            StringComparison.OrdinalIgnoreCase)
            ? Swedish
            : English;
        if (Application.Current?.Resources is { } resources)
        {
            foreach (var (key, value) in translations)
                resources[key] = value;
        }

        return culture;
    }
}
