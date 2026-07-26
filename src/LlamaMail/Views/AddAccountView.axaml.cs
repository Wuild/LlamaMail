using Avalonia.Controls;
using Avalonia.Interactivity;
using LlamaMail.Models;
using LlamaMail.Services;

namespace LlamaMail.Views;

public partial class AddAccountView : UserControl
{
    private AccountService? _accountService;
    private int _step = 1;
    private string _incomingProtocol = "imap";

    public event EventHandler? AccountAdded;
    public event EventHandler? CancelRequested;
    public long? AddedAccountId { get; private set; }

    public AddAccountView()
    {
        InitializeComponent();
    }

    public void Initialize(AccountService accountService)
    {
        _accountService = accountService;
    }

    public void SetSidebarWidth(double width)
    {
        RootGrid.ColumnDefinitions[0].Width = new GridLength(Math.Max(0, width));
    }

    private void EmailBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ImapUsernameBox.Text))
            ImapUsernameBox.Text = EmailBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(SmtpUsernameBox.Text))
            SmtpUsernameBox.Text = EmailBox.Text?.Trim();
    }

    private void SelectProvider_Click(object? sender, RoutedEventArgs e)
    {
        _incomingProtocol = (sender as Button)?.Tag?.ToString() == "pop3" ? "pop3" : "imap";
        IncomingProtocolBox.SelectedIndex = _incomingProtocol == "pop3" ? 1 : 0;
        UpdateIncomingProtocol();
        StatusText.Text = "";
        ShowStep(2);
    }

    private async void Next_Click(object? sender, RoutedEventArgs e)
    {
        if (_step == 1)
        {
            StatusText.Text = "Choose an email provider.";
            return;
        }

        if (_step == 2)
        {
            var email = EmailBox.Text?.Trim() ?? "";
            if (!email.Contains('@') || string.IsNullOrWhiteSpace(ImapPasswordBox.Text))
            {
                StatusText.Text = "Enter your email address and password or app password.";
                return;
            }

            if (string.IsNullOrWhiteSpace(ImapUsernameBox.Text))
                ImapUsernameBox.Text = email;
            if (string.IsNullOrWhiteSpace(SmtpUsernameBox.Text))
                SmtpUsernameBox.Text = email;

            if (_accountService is null)
                return;

            NextButton.IsEnabled = false;
            BackButton.IsEnabled = false;
            StatusText.Foreground = Avalonia.Media.Brush.Parse("#A9CFF3");
            StatusText.Text = $"Autodiscovering {_incomingProtocol.ToUpperInvariant()} and SMTP settings…";
            try
            {
                var discovered = await _accountService.DiscoverAsync(email, _incomingProtocol);
                ImapHostBox.Text = discovered.IncomingHost;
                ImapPortBox.Text = discovered.IncomingPort.ToString();
                ImapSecureBox.IsChecked = discovered.IncomingSecure;
                SmtpHostBox.Text = discovered.SmtpHost;
                SmtpPortBox.Text = discovered.SmtpPort.ToString();
                SmtpSecureBox.IsChecked = discovered.SmtpSecure;
                var dav = await _accountService.DiscoverDavAsync(
                    email,
                    ImapUsernameBox.Text?.Trim() ?? email,
                    ImapPasswordBox.Text ?? "",
                    discovered.IncomingHost);
                CardDavUrlBox.Text = dav.CardDavUrl;
                CalDavUrlBox.Text = dav.CalDavUrl;
                CardDavUsernameBox.Text = email;
                CalDavUsernameBox.Text = email;
                ShowStep(3);
                StatusText.Foreground = Avalonia.Media.Brush.Parse("#8ED6A0");
                var davSummary = dav.CardDavUrl is not null || dav.CalDavUrl is not null
                    ? " DAV services were discovered too."
                    : " DAV services were not advertised; manual URLs remain optional.";
                StatusText.Text = $"Settings found using {discovered.Source}.{davSummary}";
            }
            catch (Exception exception)
            {
                StatusText.Foreground = Avalonia.Media.Brush.Parse("#F3A9AF");
                StatusText.Text = $"Autodiscovery failed: {exception.Message}";
            }
            finally
            {
                NextButton.IsEnabled = true;
                BackButton.IsEnabled = true;
            }
        }
    }

    private void Back_Click(object? sender, RoutedEventArgs e)
    {
        if (_step == 1)
        {
            CancelRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        ShowStep(_step - 1);
    }

    private void ShowStep(int step)
    {
        _step = Math.Clamp(step, 1, 3);
        ProviderStep.IsVisible = _step == 1;
        CredentialsStep.IsVisible = _step == 2;
        AdvancedStep.IsVisible = _step == 3;
        ProgressOne.Classes.Set("complete", true);
        ProgressTwo.Classes.Set("complete", _step >= 2);
        ProgressThree.Classes.Set("complete", _step >= 3);
        StepProgressText.Text = $"STEP {_step} OF 3";
        StepTitleText.Text = _step switch
        {
            1 => "Choose a mail protocol",
            2 => "Sign in",
            _ => "Advanced setup"
        };
        BackButton.Content = _step == 1 ? "Cancel" : "Back";
        NextButton.IsVisible = _step < 3;
        AddButton.IsVisible = _step == 3;
        StatusText.Text = "";
    }

    private async void Add_Click(object? sender, RoutedEventArgs e)
    {
        if (_accountService is null)
            return;

        AddButton.IsEnabled = false;
        StatusText.Text = $"Verifying {_incomingProtocol.ToUpperInvariant()} and SMTP credentials…";
        try
        {
            var request = BuildRequest();
            AddedAccountId = await _accountService.AddAccountAsync(request);
            AccountAdded?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
            AddButton.IsEnabled = true;
        }
    }

    private AddMailAccountRequest BuildRequest()
    {
        if (!int.TryParse(ImapPortBox.Text, out var imapPort) ||
            !int.TryParse(SmtpPortBox.Text, out var smtpPort))
        {
            throw new ArgumentException("Ports must be numbers.");
        }

        var email = EmailBox.Text?.Trim() ?? "";
        var imapPassword = ImapPasswordBox.Text ?? "";
        var smtpPassword = string.IsNullOrEmpty(SmtpPasswordBox.Text)
            ? imapPassword
            : SmtpPasswordBox.Text;

        return new AddMailAccountRequest(
            Email: email,
            DisplayName: DisplayNameBox.Text?.Trim() ?? "",
            Provider: "custom",
            IncomingProtocol: _incomingProtocol,
            ImapHost: ImapHostBox.Text?.Trim() ?? "",
            ImapPort: imapPort,
            ImapSecure: ImapSecureBox.IsChecked == true,
            ImapUsername: string.IsNullOrWhiteSpace(ImapUsernameBox.Text) ? email : ImapUsernameBox.Text.Trim(),
            ImapPassword: imapPassword,
            SmtpHost: SmtpHostBox.Text?.Trim() ?? "",
            SmtpPort: smtpPort,
            SmtpSecure: SmtpSecureBox.IsChecked == true,
            SmtpUsername: string.IsNullOrWhiteSpace(SmtpUsernameBox.Text) ? email : SmtpUsernameBox.Text.Trim(),
            SmtpPassword: smtpPassword,
            CardDavUrl: string.IsNullOrWhiteSpace(CardDavUrlBox.Text) ? null : CardDavUrlBox.Text.Trim(),
            CardDavUsername: string.IsNullOrWhiteSpace(CardDavUsernameBox.Text)
                ? email
                : CardDavUsernameBox.Text.Trim(),
            CardDavPassword: string.IsNullOrWhiteSpace(CardDavPasswordBox.Text)
                ? imapPassword
                : CardDavPasswordBox.Text,
            CalDavUrl: string.IsNullOrWhiteSpace(CalDavUrlBox.Text) ? null : CalDavUrlBox.Text.Trim(),
            CalDavUsername: string.IsNullOrWhiteSpace(CalDavUsernameBox.Text)
                ? email
                : CalDavUsernameBox.Text.Trim(),
            CalDavPassword: string.IsNullOrWhiteSpace(CalDavPasswordBox.Text)
                ? imapPassword
                : CalDavPasswordBox.Text,
            SyncEmail: SyncEmailBox.IsChecked == true,
            SyncContacts: SyncContactsBox.IsChecked == true,
            SyncCalendar: SyncCalendarBox.IsChecked == true);
    }

    private void IncomingProtocol_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
            return;
        _incomingProtocol = (IncomingProtocolBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "pop3"
            ? "pop3"
            : "imap";
        UpdateIncomingProtocol();
    }

    private void UpdateIncomingProtocol()
    {
        var isPop3 = _incomingProtocol == "pop3";
        IncomingMailLabel.Text = $"INCOMING MAIL ({_incomingProtocol.ToUpperInvariant()})";
        ImapHostBox.PlaceholderText = isPop3 ? "pop3.example.com" : "imap.example.com";
        if (string.IsNullOrWhiteSpace(ImapHostBox.Text))
            ImapPortBox.Text = isPop3 ? "995" : "993";
    }
}
