using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LlamaMail.ViewModels;
using LlamaMail.Views.Controls;
using MimeKit;

namespace LlamaMail.Views;

public partial class SettingsWindow : Window
{
    private MainViewModel? _signatureViewModel;
    private HtmlComposerView? _signatureEditor;
    private long? _signatureAccountId;
    private bool _loadingSignatureEditor;
    private bool _updatingSignatureModel;
    private bool _isOpened;
    private bool _isClosed;

    public SettingsWindow()
    {
        InitializeComponent();
        DataContextChanged += SettingsWindow_DataContextChanged;
        Opened += SettingsWindow_Opened;
        Closed += SettingsWindow_Closed;
    }

    private void SettingsWindow_Opened(object? sender, EventArgs e)
    {
        _isOpened = true;
        SynchronizeSignatureEditor();
    }

    private void SettingsWindow_DataContextChanged(object? sender, EventArgs e)
    {
        if (_signatureViewModel is not null)
            _signatureViewModel.PropertyChanged -= SignatureViewModel_PropertyChanged;

        _signatureViewModel = DataContext as MainViewModel;
        if (_signatureViewModel is not null)
            _signatureViewModel.PropertyChanged += SignatureViewModel_PropertyChanged;
        SynchronizeSignatureEditor();
    }

    private void SettingsWindow_Closed(object? sender, EventArgs e)
    {
        _isClosed = true;
        if (_signatureViewModel is not null)
            _signatureViewModel.PropertyChanged -= SignatureViewModel_PropertyChanged;
        if (_signatureEditor is not null)
        {
            _signatureEditor.ContentChanged -= SignatureEditor_ContentChanged;
            _signatureEditor.FormatStateChanged -= SignatureEditor_FormatStateChanged;
        }
    }

    private void SignatureViewModel_PropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (_updatingSignatureModel ||
            e.PropertyName is not (
                nameof(MainViewModel.SelectedAccount) or
                nameof(MainViewModel.AccountSignatureText) or
                nameof(MainViewModel.AccountSignatureIsHtml) or
                nameof(MainViewModel.CurrentSettingsPage)))
            return;

        // ShowAccountSettings updates the selected account and then loads its
        // editor fields synchronously. Deferring avoids briefly loading the
        // previous account's signature into the new account.
        Dispatcher.UIThread.Post(
            SynchronizeSignatureEditor,
            DispatcherPriority.Background);
    }

    private void SynchronizeSignatureEditor()
    {
        if (!_isOpened ||
            _isClosed ||
            _signatureViewModel is not
            {
                IsAccountSettings: true,
                SelectedAccount: { } account
            } viewModel)
            return;

        var editor = EnsureSignatureEditor();
        _signatureAccountId = account.Id;
        _loadingSignatureEditor = true;
        editor.SetContent(
            viewModel.AccountSignatureIsHtml
                ? viewModel.AccountSignatureText
                : null,
            viewModel.AccountSignatureIsHtml
                ? null
                : viewModel.AccountSignatureText);
    }

    private HtmlComposerView EnsureSignatureEditor()
    {
        if (_signatureEditor is not null)
            return _signatureEditor;

        _signatureEditor = new HtmlComposerView
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _signatureEditor.ContentChanged += SignatureEditor_ContentChanged;
        _signatureEditor.FormatStateChanged += SignatureEditor_FormatStateChanged;
        if (Application.Current is App app)
        {
            var settings = app.Services.Settings.Current;
            var language = settings.Language == "system"
                ? CultureInfo.CurrentUICulture.Name
                : settings.Language;
            _signatureEditor.ConfigureSpellcheck(
                settings.SpellcheckEnabled,
                language);
        }
        SignatureEditorHost.Content = _signatureEditor;
        return _signatureEditor;
    }

    private void SignatureEditor_ContentChanged(object? sender, EventArgs e)
    {
        if (_loadingSignatureEditor)
        {
            _loadingSignatureEditor = false;
            return;
        }
        if (_isClosed ||
            _signatureViewModel is not
            {
                IsAccountSettings: true,
                SelectedAccount: { } account
            } viewModel ||
            account.Id != _signatureAccountId ||
            _signatureEditor is null)
            return;

        var html = _signatureEditor.Html;
        if (string.IsNullOrWhiteSpace(_signatureEditor.PlainText) &&
            !html.Contains("<img", StringComparison.OrdinalIgnoreCase))
            html = "";

        _updatingSignatureModel = true;
        try
        {
            viewModel.AccountSignatureText = html;
            viewModel.AccountSignatureIsHtml = true;
        }
        finally
        {
            _updatingSignatureModel = false;
        }
    }

    private async void SignatureFormat_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (sender is Button { Tag: string command } &&
            _signatureEditor is not null)
            await _signatureEditor.FormatAsync(command);
    }

    private void SignatureEditor_FormatStateChanged(
        object? sender,
        EditorFormatState state)
    {
        var active = (state.ActiveCommands ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var button in SignatureFormattingToolbar
                     .GetVisualDescendants()
                     .OfType<Button>())
        {
            if (button.Tag is string command)
                button.Classes.Set("active", active.Contains(command));
        }
    }

    private async void SignatureUndo_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (_signatureEditor is not null)
            await _signatureEditor.UndoAsync();
    }

    private async void SignatureRedo_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (_signatureEditor is not null)
            await _signatureEditor.RedoAsync();
    }

    private async void SignatureInsertImage_Click(
        object? sender,
        RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = "Insert signature image",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Images")
                    {
                        Patterns =
                        [
                            "*.png", "*.jpg", "*.jpeg", "*.gif",
                            "*.webp", "*.bmp", "*.svg"
                        ]
                    }
                ]
            });
        if (files.FirstOrDefault() is not IStorageFile image)
            return;

        await using var stream = await image.OpenReadAsync();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        var contentType = MimeTypes.GetMimeType(image.Name);
        var dataUrl =
            $"data:{contentType};base64,{Convert.ToBase64String(memory.ToArray())}";
        var alt = Regex.Replace(
            Path.GetFileNameWithoutExtension(image.Name),
            @"[^\p{L}\p{N}\s_-]",
            "");
        if (_signatureEditor is not null)
            await _signatureEditor.InsertImageAsync(dataUrl, alt);
    }

    private async void AddAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel viewModel)
            return;

        var dialog = new AddAccountWindow(app.Services.Accounts);
        if (await dialog.ShowDialog<bool>(this) &&
            dialog.AddedAccountId is { } accountId)
            await viewModel.RefreshAndSyncAccountAsync(accountId);
    }

    private async void DeleteAccount_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel { SelectedAccount: { } account } viewModel)
            return;

        var cancelButton = new Button
        {
            Content = "Cancel",
            MinWidth = 88,
            Height = 36,
            IsCancel = true
        };
        var deleteButton = new Button
        {
            Content = "Delete account",
            MinWidth = 122,
            Height = 36,
            IsDefault = true
        };
        deleteButton.Classes.Add("danger");

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancelButton, deleteButton }
        };
        Grid.SetRow(actions, 1);
        var confirmation = new Window
        {
            Title = "Delete account",
            Icon = Icon,
            Width = 480,
            Height = 235,
            MinWidth = 420,
            CanResize = false,
            CanMinimize = false,
            CanMaximize = false,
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
                        Spacing = 9,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = $"Delete {account.DisplayLabel}?",
                                FontSize = 20,
                                FontWeight = FontWeight.SemiBold
                            },
                            new TextBlock
                            {
                                Text = account.Email,
                                Foreground = Brushes.Gray
                            },
                            new TextBlock
                            {
                                Text = "This removes the account, stored credentials, and all locally synchronized mail, contacts, and calendars. This cannot be undone.",
                                TextWrapping = TextWrapping.Wrap
                            }
                        }
                    },
                    actions
                }
            }
        };
        confirmation.Classes.Add("llama-window");
        cancelButton.Click += (_, _) => confirmation.Close(false);
        deleteButton.Click += (_, _) => confirmation.Close(true);

        if (!await confirmation.ShowDialog<bool>(this))
            return;

        var triggerButton = sender as Button;
        if (triggerButton is not null)
            triggerButton.IsEnabled = false;
        try
        {
            await viewModel.DeleteSelectedAccountAsync();
            if (viewModel.HasNoAccounts && Owner is MainWindow mainWindow)
            {
                Close();
                await mainWindow.PromptForAccountAsync();
            }
        }
        catch (Exception exception)
        {
            viewModel.SettingsStatus =
                $"Could not delete account: {exception.Message}";
        }
        finally
        {
            if (triggerButton is not null)
                triggerButton.IsEnabled = true;
        }
    }

    private async void ManageFilters_Click(object? sender, RoutedEventArgs e)
    {
        if (Application.Current is not App app ||
            DataContext is not MainViewModel { SelectedAccount: { } account })
            return;

        var window = new MailFiltersWindow(app.Services, account);
        await window.ShowDialog(this);
    }
}
