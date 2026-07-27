using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using LlamaMail.Models;
using LlamaMail.Services;
using LlamaMail.Views.Controls;
using MimeKit;

namespace LlamaMail.Views;

public partial class ComposeWindow : Window
{
    private readonly MailSendService? _mailSend;
    private string? _inReplyTo;
    private IReadOnlyList<string> _references = [];
    private int _suggestionLoadRevision;
    private readonly SemaphoreSlim _draftSaveLock = new(1, 1);
    private CancellationTokenSource? _draftAutosave;
    private string? _draftSessionId;
    private bool _draftTrackingReady;
    private bool _draftDirty;
    private bool _draftSaveInProgress;
    private bool _allowClose;
    private bool _sending;
    private bool _isClosed;

    public ComposeWindow()
    {
        InitializeComponent();
        BodyEditor.FormatStateChanged += BodyEditor_FormatStateChanged;
        BodyEditor.ContentChanged += BodyEditor_ContentChanged;
        InitializeEmojiPicker();
        InitializeTextColorPicker();
        ToInput.ConnectRightAddon();
        AddHandler(
            PointerPressedEvent,
            ComposeWindow_PointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        SubjectBox.TextChanged += (_, _) => MarkDraftDirty();
        ToInput.Recipients.CollectionChanged += (_, _) => MarkDraftDirty();
        CcInput.Recipients.CollectionChanged += (_, _) => MarkDraftDirty();
        BccInput.Recipients.CollectionChanged += (_, _) => MarkDraftDirty();
        ToInput.DraftTextChanged += (_, _) => MarkDraftDirty();
        CcInput.DraftTextChanged += (_, _) => MarkDraftDirty();
        BccInput.DraftTextChanged += (_, _) => MarkDraftDirty();
        Closing += ComposeWindow_Closing;
        Closed += ComposeWindow_Closed;
    }

    public ComposeWindow(
        MailSendService mailSend,
        IEnumerable<MailAccount> accounts,
        MailAccount? selectedAccount,
        string? recipient = null,
        string? subject = null,
        string? body = null,
        string? inReplyTo = null,
        IReadOnlyList<string>? references = null) : this()
    {
        _mailSend = mailSend;
        _inReplyTo = inReplyTo;
        _references = references ?? [];
        var model = new ComposeWindowModel(accounts, selectedAccount);
        model.Attachments.CollectionChanged += (_, _) =>
        {
            UpdateAttachmentSummary();
            MarkDraftDirty();
        };
        DataContext = model;
        UpdateAttachmentSummary();
        if (Application.Current is App app)
        {
            var settings = app.Services.Settings.Current;
            var language = settings.Language == "system"
                ? CultureInfo.CurrentUICulture.Name
                : settings.Language;
            BodyEditor.ConfigureSpellcheck(settings.SpellcheckEnabled, language);
        }
        ToInput.SetRecipients(recipient);
        SubjectBox.Text = subject;
        SetInitialBody(body, model.SelectedAccount);
        Opened += OnOpened;
    }

    public ComposeWindow(
        MailSendService mailSend,
        IEnumerable<MailAccount> accounts,
        LocalDraft draft) : this(
            mailSend,
            accounts,
            accounts.FirstOrDefault(account => account.Id == draft.AccountId),
            draft.Recipients,
            draft.Subject,
            draft.Body,
            draft.InReplyTo,
            draft.References)
    {
        _draftSessionId = draft.SessionId;
        CcInput.SetRecipients(draft.Cc);
        BccInput.SetRecipients(draft.Bcc);
        BodyEditor.SetContent(draft.HtmlBody, draft.Body);
        if (DataContext is ComposeWindowModel model)
        {
            foreach (var attachment in draft.Attachments)
                model.Attachments.Add(attachment);
        }
        DraftStatusText.Text = "Draft saved locally";
        DraftStatusBadge.IsVisible = true;
        DiscardDraftButton.IsVisible = true;
    }

    private void SetInitialBody(string? body, MailAccount? account)
    {
        var signature = account?.SignatureText?.Trim();
        if (string.IsNullOrWhiteSpace(signature))
        {
            BodyEditor.SetContent(null, body);
            return;
        }

        var bodyHtml = PlainTextBlockToHtml(body);
        var signatureHtml = account?.SignatureIsHtml == true
            ? signature
            : PlainTextBlockToHtml(signature);
        var plainSignature = account?.SignatureIsHtml == true
            ? WebUtility.HtmlDecode(Regex.Replace(signature, "<[^>]+>", " ")).Trim()
            : signature;
        var plainBody = body?.TrimEnd() ?? "";

        BodyEditor.SetContent(
            $"{bodyHtml}<p><br></p><div data-llamamail-signature=\"true\"><hr>{signatureHtml}</div>",
            string.IsNullOrWhiteSpace(plainBody)
                ? $"\n\n{plainSignature}"
                : $"{plainBody}\n\n\n{plainSignature}");
    }

    private static string PlainTextBlockToHtml(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var encoded = WebUtility.HtmlEncode(text)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        return $"<p>{encoded.Replace("\n", "<br>", StringComparison.Ordinal)}</p>";
    }

    private async void Send_Click(object? sender, RoutedEventArgs e)
    {
        if (_mailSend is null ||
            DataContext is not ComposeWindowModel model ||
            model.SelectedAccount is null)
        {
            await ShowSendErrorAsync("Select a sending account.");
            return;
        }
        if (!ToInput.CommitPending() ||
            !CcInput.CommitPending() ||
            !BccInput.CommitPending())
        {
            await ShowSendErrorAsync("Enter a valid email address.");
            return;
        }
        if (ToInput.Recipients.Count == 0 &&
            CcInput.Recipients.Count == 0 &&
            BccInput.Recipients.Count == 0)
        {
            await ShowSendErrorAsync("Add at least one recipient.");
            return;
        }

        if (sender is Button sendButton)
            sendButton.IsEnabled = false;
        SendProgressNotificationWindow? notification = null;
        try
        {
            _sending = true;
            StopDraftAutosave();
            await BodyEditor.FlushAsync();
            notification = new SendProgressNotificationWindow(
                model.SelectedAccount.DisplayLabel,
                SubjectBox.Text);
            Hide();
            notification.Show();
            await _mailSend.SendAsync(
                model.SelectedAccount.Id,
                ToInput.Value,
                CcInput.Value,
                BccInput.Value,
                SubjectBox.Text ?? "",
                BodyEditor.PlainText,
                model.Attachments.ToArray(),
                BodyEditor.Html,
                _inReplyTo,
                _references,
                draftSessionId: _draftSessionId);
            notification.ShowSent();
            _allowClose = true;
            Close(true);
        }
        catch (Exception exception)
        {
            notification?.Close();
            if (!IsVisible)
                Show();
            Activate();
            await ShowSendErrorAsync(exception.Message);
            if (sender is Button retryButton)
                retryButton.IsEnabled = true;
            _sending = false;
        }
    }

    private async void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        StopDraftAutosave();
        if (_mailSend is not null &&
            !string.IsNullOrWhiteSpace(_draftSessionId) &&
            DataContext is ComposeWindowModel { SelectedAccount: { } account })
        {
            if (sender is Button button)
                button.IsEnabled = false;
            try
            {
                await _mailSend.DeleteDraftAsync(account.Id, _draftSessionId);
            }
            catch (Exception exception)
            {
                DraftStatusBadge.IsVisible = true;
                DraftStatusText.Text = $"Discard failed: {exception.Message}";
                if (sender is Button retryButton)
                    retryButton.IsEnabled = true;
                return;
            }
        }

        _allowClose = true;
        Close(false);
    }

    private void CcBccToggle_Click(object? sender, RoutedEventArgs e)
    {
        ToInput.DismissSuggestions();
        CcBccPanel.IsVisible = !CcBccPanel.IsVisible;
        CcBccToggleButton.Content = CcBccPanel.IsVisible ? "Hide Cc/Bcc" : "Cc/Bcc";
    }

    private async void AddAttachments_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach files",
            AllowMultiple = true
        });
        await AddStorageFilesAsync(files.OfType<IStorageFile>());
    }

    private async void Format_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string command })
            await BodyEditor.FormatAsync(command);
    }

    private void BodyEditor_FormatStateChanged(
        object? sender,
        EditorFormatState state)
    {
        var active = (state.ActiveCommands ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var button in FormattingToolbar
                     .GetVisualDescendants()
                     .OfType<Button>())
        {
            if (button.Tag is string command)
                button.Classes.Set("active", active.Contains(command));
        }
    }

    private void BodyEditor_ContentChanged(object? sender, EventArgs e)
    {
        var count = BodyEditor.PlainText
            .Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries)
            .Length;
        ComposeWordCountText.Text =
            $"{count} word{(count == 1 ? "" : "s")}";
        MarkDraftDirty();
    }

    private async void Undo_Click(object? sender, RoutedEventArgs e) =>
        await BodyEditor.UndoAsync();

    private async void Redo_Click(object? sender, RoutedEventArgs e) =>
        await BodyEditor.RedoAsync();

    private void Emoji_Click(object? sender, RoutedEventArgs e)
    {
        EmojiPopup.IsOpen = !EmojiPopup.IsOpen;
    }

    private void InitializeEmojiPicker()
    {
        var categories = new (string Name, string Icon, string[] Emojis)[]
        {
            ("Smileys", "😀",
            [
                "😀","😃","😄","😁","😆","😅","😂","🤣","🥲","😊","😇","🙂","🙃","😉",
                "😌","😍","🥰","😘","😗","😙","😚","😋","😛","😝","😜","🤪","🤨","🧐",
                "🤓","😎","🥸","🤩","🥳","🙂‍↕️","😏","😒","🙂‍↔️","😞","😔","😟","😕","🙁",
                "☹️","😣","😖","😫","😩","🥺","😢","😭","😤","😠","😡","🤬","🤯","😳",
                "🥵","🥶","😱","😨","😰","😥","😓","🤗","🤔","🫣","🤭","🫢","🫡","🤫",
                "🫠","🤥","😶","🫥","😐","🫤","😑","😬","🙄","😯","😦","😧","😮","😲",
                "🥱","😴","🤤","😪","😵","😵‍💫","🤐","🥴","🤢","🤮","🤧","😷","🤒","🤕"
            ]),
            ("People", "👋",
            [
                "👋","🤚","🖐️","✋","🖖","🫱","🫲","🫳","🫴","👌","🤌","🤏","✌️","🤞",
                "🫰","🤟","🤘","🤙","👈","👉","👆","👇","☝️","🫵","👍","👎","✊","👊",
                "🤛","🤜","👏","🙌","🫶","👐","🤲","🤝","🙏","✍️","💅","🤳","💪","🦾",
                "🦿","🦵","🦶","👂","👃","🧠","🫀","🫁","🦷","👀","👁️","👅","👄","🫦",
                "👶","🧒","👦","👧","🧑","👱","👨","🧔","👩","🧓","👴","👵","🙍","🙎",
                "🙅","🙆","💁","🙋","🧏","🙇","🤦","🤷","🧑‍⚕️","🧑‍🎓","🧑‍🏫","🧑‍⚖️",
                "🧑‍🌾","🧑‍🍳","🧑‍🔧","🧑‍🏭","🧑‍💼","🧑‍🔬","🧑‍💻","🧑‍🎤","🧑‍🎨",
                "🧑‍✈️","🧑‍🚀","🧑‍🚒","👮","🕵️","💂","🥷","👷","🫅","🤴","👸"
            ]),
            ("Animals", "🐻",
            [
                "🐵","🐒","🦍","🦧","🐶","🐕","🦮","🐕‍🦺","🐩","🐺","🦊","🦝","🐱","🐈",
                "🦁","🐯","🐅","🐆","🐴","🫎","🫏","🐎","🦄","🦓","🦌","🦬","🐮","🐂",
                "🐃","🐄","🐷","🐖","🐗","🐽","🐏","🐑","🐐","🐪","🐫","🦙","🦒","🐘",
                "🦣","🦏","🦛","🐭","🐁","🐀","🐹","🐰","🐇","🐿️","🦫","🦔","🦇","🐻",
                "🐻‍❄️","🐨","🐼","🦥","🦦","🦨","🦘","🦡","🐾","🦃","🐔","🐓","🐣",
                "🐤","🐥","🐦","🐧","🕊️","🦅","🦆","🦢","🦉","🦤","🪶","🦩","🦚","🦜",
                "🐸","🐊","🐢","🦎","🐍","🐲","🐉","🦕","🦖","🐳","🐬","🦭","🐟","🐠",
                "🐡","🦈","🐙","🐚","🪸","🪼","🐌","🦋","🐛","🐜","🐝","🪲","🐞","🕷️"
            ]),
            ("Food", "🍕",
            [
                "🍏","🍎","🍐","🍊","🍋","🍋‍🟩","🍌","🍉","🍇","🍓","🫐","🍈","🍒","🍑",
                "🥭","🍍","🥥","🥝","🍅","🍆","🥑","🥦","🫛","🥬","🥒","🌶️","🫑","🌽",
                "🥕","🫒","🧄","🧅","🥔","🍠","🫘","🥐","🥯","🍞","🥖","🥨","🧀","🥚",
                "🍳","🧈","🥞","🧇","🥓","🥩","🍗","🍖","🌭","🍔","🍟","🍕","🫓","🥪",
                "🥙","🧆","🌮","🌯","🫔","🥗","🥘","🫕","🥫","🍝","🍜","🍲","🍛","🍣",
                "🍱","🥟","🦪","🍤","🍙","🍚","🍘","🍥","🥠","🥮","🍢","🍡","🍧","🍨",
                "🍦","🥧","🧁","🍰","🎂","🍮","🍭","🍬","🍫","🍿","🍩","🍪","🌰","🥜",
                "🍯","☕","🫖","🍵","🧃","🥤","🧋","🍺","🍻","🥂","🍷","🥃","🍸","🍹"
            ]),
            ("Activities", "⚽",
            [
                "⚽","🏀","🏈","⚾","🥎","🎾","🏐","🏉","🥏","🎱","🪀","🏓","🏸","🏒",
                "🏑","🥍","🏏","🪃","🥅","⛳","🪁","🏹","🎣","🤿","🥊","🥋","🎽","🛹",
                "🛼","🛷","⛸️","🥌","🎿","⛷️","🏂","🪂","🏋️","🤼","🤸","⛹️","🤺","🤾",
                "🏌️","🏇","🧘","🏄","🏊","🤽","🚣","🧗","🚴","🚵","🎪","🤹","🎭","🩰",
                "🎨","🎬","🎤","🎧","🎼","🎹","🥁","🪘","🎷","🎺","🪗","🎸","🪕","🎻",
                "🎲","♟️","🎯","🎳","🎮","🎰","🧩","🪄","🧸","🪅","🪩","🎉","🎊","🎈"
            ]),
            ("Travel", "🚀",
            [
                "🚗","🚕","🚙","🚌","🚎","🏎️","🚓","🚑","🚒","🚐","🛻","🚚","🚛","🚜",
                "🦯","🦽","🦼","🛴","🚲","🛵","🏍️","🛺","🚨","🚔","🚍","🚘","🚖","🚡",
                "🚠","🚟","🚃","🚋","🚞","🚝","🚄","🚅","🚈","🚂","🚆","🚇","🚊","🚉",
                "✈️","🛫","🛬","🛩️","💺","🛰️","🚀","🛸","🚁","🛶","⛵","🚤","🛥️","🛳️",
                "⛴️","🚢","⚓","🛟","⛽","🚧","🚦","🚥","🗺️","🗿","🗽","🗼","🏰","🏯",
                "🏟️","🎡","🎢","🎠","⛲","⛱️","🏖️","🏝️","🏜️","🌋","⛰️","🏕️","🛖",
                "🏠","🏡","🏢","🏥","🏦","🏨","🏪","🏫","🏛️","⛪","🕌","🛕","🕍","⛩️"
            ]),
            ("Objects", "💡",
            [
                "⌚","📱","📲","💻","⌨️","🖥️","🖨️","🖱️","🖲️","🕹️","🗜️","💽","💾",
                "💿","📀","📼","📷","📸","📹","🎥","📽️","🎞️","📞","☎️","📟","📠","📺",
                "📻","🎙️","🎚️","🎛️","🧭","⏱️","⏲️","⏰","🕰️","⌛","⏳","📡","🔋",
                "🪫","🔌","💡","🔦","🕯️","🪔","🧯","🛢️","💸","💵","💴","💶","💷","🪙",
                "💳","🪪","💎","⚖️","🪜","🧰","🪛","🔧","🔨","⚒️","🛠️","⛏️","🪚","🔩",
                "⚙️","🪤","🧱","⛓️","🧲","🔫","💣","🧨","🪓","🔪","🗡️","⚔️","🛡️","🚬",
                "⚰️","🪦","⚱️","🏺","🔮","📿","🧿","🪬","💈","⚗️","🔭","🔬","🕳️","🩹",
                "🩺","💊","💉","🩸","🧬","🦠","🧹","🪠","🧺","🧻","🚽","🚿","🛁","🧼"
            ]),
            ("Symbols", "❤️",
            [
                "❤️","🧡","💛","💚","💙","💜","🖤","🤍","🤎","🩷","🩵","🩶","💔","❤️‍🔥",
                "❤️‍🩹","❣️","💕","💞","💓","💗","💖","💘","💝","💟","☮️","✝️","☪️","🕉️",
                "☸️","✡️","🔯","🕎","☯️","☦️","🛐","⛎","♈","♉","♊","♋","♌","♍","♎",
                "♏","♐","♑","♒","♓","🆔","⚛️","☢️","☣️","📴","📳","🈶","🈚","🈸","🈺",
                "🈷️","✴️","🆚","💮","🉐","㊙️","㊗️","🈴","🈵","🈹","🈲","🅰️","🅱️",
                "🆎","🆑","🅾️","🆘","❌","⭕","🛑","⛔","📛","🚫","💯","💢","♨️","🚷",
                "🚯","🚳","🚱","🔞","📵","⚠️","❗","❕","❓","❔","‼️","⁉️","✅","☑️"
            ]),
            ("Flags", "🏳️",
            [
                "🏁","🚩","🎌","🏴","🏳️","🏳️‍🌈","🏳️‍⚧️","🏴‍☠️","🇺🇳","🇪🇺","🇸🇪","🇳🇴",
                "🇩🇰","🇫🇮","🇮🇸","🇬🇧","🇮🇪","🇫🇷","🇩🇪","🇪🇸","🇵🇹","🇮🇹","🇳🇱","🇧🇪",
                "🇨🇭","🇦🇹","🇵🇱","🇨🇿","🇺🇦","🇬🇷","🇹🇷","🇺🇸","🇨🇦","🇲🇽","🇧🇷","🇦🇷",
                "🇨🇱","🇨🇴","🇵🇪","🇯🇵","🇨🇳","🇰🇷","🇮🇳","🇮🇩","🇵🇭","🇹🇭","🇻🇳","🇸🇬",
                "🇲🇾","🇦🇺","🇳🇿","🇿🇦","🇪🇬","🇳🇬","🇰🇪","🇲🇦","🇸🇦","🇦🇪","🇮🇱","🇵🇸"
            ])
        };

        foreach (var category in categories)
        {
            var categoryButton = new Button
            {
                Content = category.Icon,
                Tag = category,
                Focusable = false
            };
            ToolTip.SetTip(categoryButton, category.Name);
            categoryButton.Classes.Add("emoji-category");
            categoryButton.Click += (_, _) =>
                ShowEmojiCategory(categoryButton, category.Emojis);
            EmojiCategoryPanel.Children.Add(categoryButton);
        }

        if (EmojiCategoryPanel.Children.FirstOrDefault() is Button first &&
            first.Tag is ValueTuple<string, string, string[]> initialCategory)
            ShowEmojiCategory(first, initialCategory.Item3);
    }

    private void ShowEmojiCategory(Button selectedCategory, IEnumerable<string> emojis)
    {
        foreach (var button in EmojiCategoryPanel.Children.OfType<Button>())
            button.Classes.Set("active", ReferenceEquals(button, selectedCategory));

        EmojiPanel.Children.Clear();
        foreach (var emoji in emojis)
        {
            var glyph = new TextBlock
            {
                Text = emoji,
                FontFamily = new Avalonia.Media.FontFamily("Segoe UI Emoji"),
                FontSize = 19,
                TextAlignment = Avalonia.Media.TextAlignment.Center,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var item = new Button
            {
                Content = glyph,
                Width = 42,
                Height = 38,
                Padding = new Thickness(0),
                Focusable = false,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            item.Click += async (_, _) =>
            {
                await BodyEditor.InsertEmojiAsync(emoji);
                EmojiPopup.IsOpen = false;
            };
            EmojiPanel.Children.Add(item);
        }
    }

    private void TextColor_Click(object? sender, RoutedEventArgs e) =>
        TextColorPopup.IsOpen = !TextColorPopup.IsOpen;

    private void InitializeTextColorPicker()
    {
        string[] colors =
        [
            "#111111", "#FFFFFF", "#64748B", "#94A3B8", "#DC2626", "#F97316",
            "#D97706", "#EAB308", "#65A30D", "#16A34A", "#059669", "#0D9488",
            "#0891B2", "#0284C7", "#2563EB", "#4F46E5", "#7C3AED", "#9333EA",
            "#C026D3", "#DB2777", "#E11D48", "#7F1D1D", "#14532D", "#1E3A8A"
        ];
        foreach (var color in colors)
        {
            var swatch = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = new Avalonia.Media.SolidColorBrush(
                    Avalonia.Media.Color.Parse(color)),
                BorderBrush = new Avalonia.Media.SolidColorBrush(
                    Avalonia.Media.Color.Parse("#667085")),
                BorderThickness = new Thickness(1)
            };
            var button = new Button
            {
                Content = swatch,
                Width = 36,
                Height = 34,
                Padding = new Thickness(0),
                Focusable = false,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            ToolTip.SetTip(button, color);
            button.Click += async (_, _) =>
            {
                await BodyEditor.FormatAsync("textColor", color);
                TextColorPopup.IsOpen = false;
            };
            TextColorPanel.Children.Add(button);
        }
    }

    private async void InsertImage_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Insert image",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Images")
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp", "*.svg"]
                }
            ]
        });
        if (files.FirstOrDefault() is IStorageFile image)
            await InsertInlineImageAsync(image);
    }

    private void ComposeWindow_PointerPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            DataContext is not ComposeWindowModel model)
            return;

        var removeTarget = this
            .GetVisualDescendants()
            .OfType<Border>()
            .FirstOrDefault(candidate =>
            {
                if (!candidate.Classes.Contains("compose-attachment-remove") ||
                    !candidate.IsVisible)
                    return false;

                var point = e.GetPosition(candidate);
                return point.X >= 0 &&
                       point.Y >= 0 &&
                       point.X <= candidate.Bounds.Width &&
                       point.Y <= candidate.Bounds.Height;
            });
        if (removeTarget is null)
            return;

        RemoveAttachment(removeTarget, model);
        e.Handled = true;
    }

    private static void RemoveAttachment(
        Border removeTarget,
        ComposeWindowModel model)
    {
        var index = removeTarget.Tag is string path
            ? model.Attachments
                .Select((attachment, attachmentIndex) =>
                    (attachment, attachmentIndex))
                .Where(item => item.attachment.Path.Equals(
                    path,
                    StringComparison.OrdinalIgnoreCase))
                .Select(item => item.attachmentIndex)
                .DefaultIfEmpty(-1)
                .First()
            : -1;
        if (index < 0 && removeTarget.DataContext is ComposeAttachment attachment)
            index = model.Attachments.IndexOf(attachment);
        if (index < 0)
            return;

        model.Attachments.RemoveAt(index);
    }

    private void Compose_DragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.None;
            AttachmentDropOverlay.IsVisible = false;
            return;
        }
        e.DragEffects = DragDropEffects.Copy;
        AttachmentDropOverlay.IsVisible = true;
        e.Handled = true;
    }

    private void Compose_DragLeave(object? sender, DragEventArgs e)
    {
        AttachmentDropOverlay.IsVisible = false;
    }

    private async void Compose_Drop(object? sender, DragEventArgs e)
    {
        AttachmentDropOverlay.IsVisible = false;
        if (!e.DataTransfer.Contains(DataFormat.File))
            return;
        var items = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().ToList();
        if (items is not null)
        {
            foreach (var image in items.Where(IsImage))
                await InsertInlineImageAsync(image);
            await AddStorageFilesAsync(items.Where(file => !IsImage(file)));
        }
        e.Handled = true;
    }

    private async Task InsertInlineImageAsync(IStorageFile file)
    {
        await using var stream = await file.OpenReadAsync();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var contentType = MimeTypes.GetMimeType(file.Name);
        var dataUrl = $"data:{contentType};base64,{Convert.ToBase64String(memory.ToArray())}";
        var alt = Regex.Replace(
            Path.GetFileNameWithoutExtension(file.Name),
            @"[^\p{L}\p{N}\s_-]",
            "");
        await BodyEditor.InsertImageAsync(dataUrl, alt);
    }

    private static bool IsImage(IStorageFile file) =>
        MimeTypes.GetMimeType(file.Name).StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private async Task AddStorageFilesAsync(IEnumerable<IStorageFile> files)
    {
        if (DataContext is not ComposeWindowModel model)
            return;

        var skipped = 0;
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                skipped++;
                continue;
            }
            if (model.Attachments.Any(
                    attachment => attachment.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                continue;
            var info = new FileInfo(path);
            model.Attachments.Add(new ComposeAttachment(
                path,
                file.Name,
                MimeTypes.GetMimeType(file.Name),
                info.Length));
        }

        if (skipped > 0)
            await ShowSendErrorAsync(
                $"Skipped {skipped} file{(skipped == 1 ? "" : "s")} without a local path.");
    }

    private async Task ShowSendErrorAsync(string message)
    {
        var close = new Button
        {
            Content = "OK",
            MinWidth = 86,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };
        close.Classes.Add("primary");
        var dialog = new Window
        {
            Title = "Could not send email",
            Icon = Icon,
            Width = 470,
            Height = 220,
            MinWidth = 400,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Grid
            {
                RowDefinitions =
                {
                    new RowDefinition(GridLength.Star),
                    new RowDefinition(GridLength.Auto)
                },
                Margin = new Thickness(22),
                Children =
                {
                    new StackPanel
                    {
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "The message was not sent",
                                FontSize = 19,
                                FontWeight = Avalonia.Media.FontWeight.SemiBold
                            },
                            new TextBlock
                            {
                                Text = message,
                                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                                Foreground = Avalonia.Media.Brushes.IndianRed
                            }
                        }
                    },
                    close
                }
            }
        };
        dialog.Classes.Add("llama-window");
        Grid.SetRow(close, 1);
        close.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private void UpdateAttachmentSummary()
    {
        if (DataContext is not ComposeWindowModel model)
            return;
        var hasAttachments = model.Attachments.Count > 0;
        AttachmentPanel.IsVisible = hasAttachments;
        AttachmentItemsScroll.IsVisible = hasAttachments;
        var total = model.Attachments.Sum(attachment => attachment.Size);
        AttachmentSummaryText.Text = hasAttachments
            ? $"{model.Attachments.Count} file{(model.Attachments.Count == 1 ? "" : "s")} · " +
              FormatBytes(total)
            : "Drop files here or use Attach";
    }

    private static string FormatBytes(long size) => size switch
    {
        >= 1_073_741_824 => $"{size / 1_073_741_824d:0.##} GB",
        >= 1_048_576 => $"{size / 1_048_576d:0.##} MB",
        >= 1024 => $"{size / 1024d:0.#} KB",
        _ => $"{size} B"
    };

    private async void OnOpened(object? sender, EventArgs e)
    {
        await LoadRecipientSuggestionsAsync();
        try
        {
            await BodyEditor.FlushAsync();
        }
        catch
        {
            // The editor may still be initializing; later edits still autosave.
        }
        _draftTrackingReady = true;
    }

    private async void FromBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        await LoadRecipientSuggestionsAsync();
        MarkDraftDirty();
    }

    private async Task LoadRecipientSuggestionsAsync()
    {
        if (Application.Current is not App app ||
            DataContext is not ComposeWindowModel { SelectedAccount: { } account })
            return;
        var revision = Interlocked.Increment(ref _suggestionLoadRevision);
        var suggestions = await app.Services.BackgroundJobs.RunAsync(
            $"recipient-suggestions:{account.Id}",
            token => app.Services.Database.GetRecipientSuggestionsAsync(
                account.Id,
                limit: 75,
                cancellationToken: token));
        if (revision != _suggestionLoadRevision ||
            DataContext is not ComposeWindowModel { SelectedAccount: { } current } ||
            current.Id != account.Id)
            return;
        ToInput.SetSuggestions(suggestions);
        CcInput.SetSuggestions(suggestions);
        BccInput.SetSuggestions(suggestions);
    }

    private void MarkDraftDirty()
    {
        if (!_draftTrackingReady || _sending || _allowClose || _isClosed)
            return;

        _draftDirty = true;
        var replacement = new CancellationTokenSource();
        var replacementToken = replacement.Token;
        var previous = Interlocked.Exchange(
            ref _draftAutosave,
            replacement);
        CancelAndDispose(previous);
        _ = AutosaveDraftAfterDelayAsync(replacementToken);
    }

    private void StopDraftAutosave()
    {
        var autosave = Interlocked.Exchange(ref _draftAutosave, null);
        CancelAndDispose(autosave);
    }

    private static void CancelAndDispose(
        CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
            return;
        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Another lifecycle path already completed cleanup.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private void ComposeWindow_Closed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _draftTrackingReady = false;
        StopDraftAutosave();
        BodyEditor.ContentChanged -= BodyEditor_ContentChanged;
        BodyEditor.FormatStateChanged -= BodyEditor_FormatStateChanged;
    }

    private async Task AutosaveDraftAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1200), cancellationToken);
            await SaveDraftNowAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // A newer edit restarted the debounce timer.
        }
    }

    private async Task<bool> SaveDraftNowAsync(
        CancellationToken cancellationToken = default)
    {
        if (_mailSend is null ||
            DataContext is not ComposeWindowModel { SelectedAccount: { } account } model)
            return false;

        await _draftSaveLock.WaitAsync(cancellationToken);
        try
        {
            if (!_draftDirty)
                return true;

            _draftSaveInProgress = true;
            try
            {
                await BodyEditor.FlushAsync();
            }
            catch
            {
                // Use the editor's last published snapshot if it is still loading.
            }

            if (!HasMeaningfulDraft(model))
            {
                _draftDirty = false;
                return true;
            }

            _draftDirty = false;
            if (!string.IsNullOrWhiteSpace(_draftSessionId))
                DraftStatusText.Text = "Saving draft…";

            _draftSessionId = await _mailSend.SaveDraftAsync(
                account.Id,
                ToInput.DraftValue,
                CcInput.DraftValue,
                BccInput.DraftValue,
                SubjectBox.Text,
                BodyEditor.PlainText,
                model.Attachments.ToArray(),
                BodyEditor.Html,
                _inReplyTo,
                _references,
                _draftSessionId,
                cancellationToken);

            DraftStatusText.Text = "Draft saved";
            DraftStatusBadge.IsVisible = true;
            DiscardDraftButton.IsVisible = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            _draftDirty = true;
            return false;
        }
        catch (Exception exception)
        {
            _draftDirty = true;
            DraftStatusText.Text = "Draft save failed";
            ToolTip.SetTip(DraftStatusBadge, exception.Message);
            DraftStatusBadge.IsVisible = true;
            return false;
        }
        finally
        {
            _draftSaveInProgress = false;
            _draftSaveLock.Release();
        }
    }

    private bool HasMeaningfulDraft(ComposeWindowModel model) =>
        !string.IsNullOrWhiteSpace(ToInput.DraftValue) ||
        !string.IsNullOrWhiteSpace(CcInput.DraftValue) ||
        !string.IsNullOrWhiteSpace(BccInput.DraftValue) ||
        !string.IsNullOrWhiteSpace(SubjectBox.Text) ||
        !string.IsNullOrWhiteSpace(BodyEditor.PlainText) ||
        BodyEditor.Html.Contains("<img", StringComparison.OrdinalIgnoreCase) ||
        model.Attachments.Count > 0;

    private async void ComposeWindow_Closing(
        object? sender,
        WindowClosingEventArgs e)
    {
        if (_allowClose || _sending ||
            (!_draftDirty && !_draftSaveInProgress))
            return;

        e.Cancel = true;
        StopDraftAutosave();
        if (!await SaveDraftNowAsync())
            return;

        _allowClose = true;
        Close(false);
    }
}

public sealed class ComposeWindowModel
{
    public ComposeWindowModel(IEnumerable<MailAccount> accounts, MailAccount? selectedAccount)
    {
        foreach (var account in accounts.Where(account => account.SyncEmail))
            Accounts.Add(account);
        SelectedAccount = selectedAccount is { SyncEmail: true }
            ? Accounts.FirstOrDefault(account => account.Id == selectedAccount.Id)
            : Accounts.FirstOrDefault();
    }

    public ObservableCollection<MailAccount> Accounts { get; } = [];
    public ObservableCollection<ComposeAttachment> Attachments { get; } = [];
    public MailAccount? SelectedAccount { get; set; }
}
