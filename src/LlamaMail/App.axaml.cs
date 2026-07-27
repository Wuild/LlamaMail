using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LlamaMail.Services;
using LlamaMail.ViewModels;
using LlamaMail.Views;
using Lucide.Avalonia;
using System.Runtime.CompilerServices;

namespace LlamaMail;

public partial class App : Application
{
    private sealed class MacOsChromeState
    {
        public double NormalTitleBarHeight { get; set; } = 28;
    }

    private static readonly ConditionalWeakTable<Window, MacOsChromeState>
        MacOsChromeStates = new();

    private AppServices? _services;
    private MainWindow? _mainWindow;
    private SplashWindow? _splashWindow;
    private TrayIcon? _trayIcon;
    private NativeMenuItem? _trayComposeMenuItem;
    private readonly UnreadBadgeIconService _unreadBadgeIcons = new();
    private bool _isQuitting;

    public AppServices Services => _services ?? throw new InvalidOperationException("Services are not initialized.");
    internal bool IsQuitting => _isQuitting;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ConfigurePlatformWindowChrome();
        LocalizationService.Apply("system");
        _trayIcon = TrayIcon.GetIcons(this)?.FirstOrDefault();
        _trayComposeMenuItem = FindTrayMenuItem("Compose email");
        ConfigureTrayMenuIcons();
        InputElement.PointerReleasedEvent.AddClassHandler<Window>(
            OnWindowPointerReleased,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        InputElement.KeyDownEvent.AddClassHandler<Window>(
            OnAttachedWindowKeyDown,
            RoutingStrategies.Bubble);
        Window.WindowOpenedEvent.AddClassHandler<Window>(
            OnWindowOpened,
            RoutingStrategies.Direct);
    }

    private void ConfigurePlatformWindowChrome()
    {
        if (!OperatingSystem.IsMacOS() ||
            Resources is not ResourceDictionary resources)
            return;

        // Extend beneath AppKit's native title bar so the window background
        // supplies its color. Content spacing follows WindowDecorationMargin
        // at runtime instead of reserving a fixed-height strip.
        resources["LlamaMailExtendClientArea"] = true;
        resources["LlamaMailTitleBarHeightHint"] = -1d;
        resources["LlamaMailWindowPadding"] = new Thickness(0);
        resources["LlamaMailMaximizedWindowPadding"] = new Thickness(0);

        if (resources.ThemeDictionaries.TryGetValue(
                ThemeVariant.Dark,
                out var darkProvider) &&
            darkProvider is ResourceDictionary darkResources)
        {
            darkResources["LlamaMailWindowBackgroundBrush"] =
                new SolidColorBrush(Color.Parse("#171A1F"));
        }

        if (resources.ThemeDictionaries.TryGetValue(
                ThemeVariant.Light,
                out var lightProvider) &&
            lightProvider is ResourceDictionary lightResources)
        {
            lightResources["LlamaMailWindowBackgroundBrush"] =
                new SolidColorBrush(Color.Parse("#E7ECF2"));
        }
    }

    private static void OnWindowOpened(Window window, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsMacOS() ||
            !window.Classes.Contains("llama-window"))
            return;

        if (window.Content is Control content)
        {
            window.Content = null;
            var chromeContent = new Grid();
            chromeContent.Classes.Add("macos-chrome-content");
            var contentHost = new Grid();
            contentHost.Classes.Add("macos-window-content");
            contentHost.Children.Add(content);
            var separator = new Border();
            separator.Classes.Add("macos-title-separator");
            contentHost.Children.Add(separator);
            chromeContent.Children.Add(contentHost);
            var title = new TextBlock { Text = window.Title };
            title.Classes.Add("macos-window-title");
            var titleHost = new Border { Child = title };
            titleHost.Classes.Add("macos-window-title-host");
            chromeContent.Children.Add(titleHost);
            window.Content = chromeContent;
        }

        window.PropertyChanged += OnMacOsWindowPropertyChanged;
        UpdateMacOsChromeInset(window);
    }

    private static void OnMacOsWindowPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is not Window window ||
            e.Property != Window.WindowDecorationMarginProperty &&
            e.Property != Window.WindowStateProperty &&
            e.Property != Window.IsExtendedIntoWindowDecorationsProperty &&
            e.Property != Window.TitleProperty)
            return;

        UpdateMacOsChromeInset(window);
        if (e.Property == Window.WindowStateProperty)
        {
            Dispatcher.UIThread.Post(
                () => UpdateMacOsChromeInset(window),
                DispatcherPriority.Render);
        }
    }

    private static void UpdateMacOsChromeInset(Window window)
    {
        var state = MacOsChromeStates.GetOrCreateValue(window);
        var reportedTop = Math.Max(0, window.WindowDecorationMargin.Top);
        if (reportedTop > 0)
            state.NormalTitleBarHeight = reportedTop;

        // The native decoration margin is more reliable than WindowState on
        // macOS transitions. AppKit can restore the traffic lights and margin
        // before Avalonia changes WindowState back from FullScreen/Maximized.
        var top = reportedTop > 0
            ? reportedTop
            : window.WindowState is WindowState.Maximized or
                WindowState.FullScreen
                ? 0
                : state.NormalTitleBarHeight;
        window.Padding = new Thickness(0);

        if (window.Content is Grid chromeContent &&
            chromeContent.Classes.Contains("macos-chrome-content"))
        {
            var contentHost = chromeContent.Children
                .OfType<Grid>()
                .FirstOrDefault(control =>
                    control.Classes.Contains("macos-window-content"));
            if (contentHost is not null)
                contentHost.Margin = new Thickness(0, top, 0, 0);

            var separator = contentHost?.Children
                .OfType<Border>()
                .FirstOrDefault(control =>
                    control.Classes.Contains("macos-title-separator"));
            if (separator is not null)
                separator.IsVisible = top > 0;

            var titleHost = chromeContent.Children
                .OfType<Border>()
                .FirstOrDefault(control =>
                    control.Classes.Contains("macos-window-title-host"));
            if (titleHost is not null)
            {
                titleHost.Height = top;
                titleHost.IsVisible = top > 0;
                if (titleHost.Child is TextBlock title)
                    title.Text = window.Title;
            }
        }
    }

    private static void OnWindowPointerReleased(Window window, PointerReleasedEventArgs e)
    {
        if (e.Source is not Visual source)
            return;

        var route = source
            .GetVisualAncestors()
            .Prepend(source)
            .OfType<Control>();
        var clickedInteractiveControl = route.Any(control =>
            control.Focusable ||
            control is Button or MenuItem or ListBoxItem or TreeViewItem or
                TabItem ||
            control.Classes.Contains("recipient-input") ||
            control.Cursor is not null);
        if (clickedInteractiveControl)
            return;

        var focusManager = window.FocusManager;
        var focusedBeforeClick = focusManager?.GetFocusedElement();
        if (focusManager is null || focusedBeforeClick is null)
            return;

        // Wait until release routing and Click handlers have completed. This
        // keeps background-click unfocus behavior from racing the control that
        // is supposed to handle the same click.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!e.Handled &&
                    ReferenceEquals(
                        focusManager.GetFocusedElement(),
                        focusedBeforeClick))
                    focusManager.Focus(null);
            },
            DispatcherPriority.Background);
    }

    private static void OnAttachedWindowKeyDown(Window window, KeyEventArgs e)
    {
        if (e.Key != Key.Escape ||
            e.KeyModifiers != KeyModifiers.None ||
            window.Owner is null)
            return;

        e.Handled = true;
        window.Close();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _services = new AppServices();
            desktop.ShutdownRequested += (_, _) =>
            {
                // macOS raises this event for Dock > Quit and the application
                // menu's Quit command. Mark it before Window.Closing runs so
                // minimize-to-tray does not turn an explicit quit into Hide.
                _isQuitting = true;

                // If another window cancels shutdown (for example while
                // saving a draft), the dispatcher keeps running. Restore the
                // normal close-to-tray behavior in that case. On successful
                // shutdown this callback is never reached.
                Dispatcher.UIThread.Post(
                    () => _isQuitting = false,
                    DispatcherPriority.Background);
            };
            desktop.Exit += (_, _) =>
            {
                _isQuitting = true;
                try
                {
                    if (_mainWindow?.DataContext is MainViewModel viewModel)
                        viewModel.FlushPendingSettingsAsync()
                            .GetAwaiter()
                            .GetResult();
                }
                finally
                {
                    _services.Dispose();
                }
            };
            _splashWindow = new SplashWindow();
            desktop.MainWindow = _splashWindow;
            Dispatcher.UIThread.Post(
                () => CompleteStartupAsync(desktop),
                DispatcherPriority.Loaded);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async void CompleteStartupAsync(
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_services is null || _splashWindow is null)
            return;
        var splash = _splashWindow;

        try
        {
            splash.SetStatus("Loading configuration…");
            await _services.InitializeAsync();

            splash.SetStatus("Loading accounts and local mail…");
            var viewModel = new MainViewModel(_services);
            await viewModel.InitializeAsync();
            if (viewModel.HasAccounts && !viewModel.OnboardingCompleted)
                await viewModel.CompleteOnboardingAsync();

            splash.SetStatus("Checking for updatesâ€¦");
            splash.SetIndeterminateProgress();
            var updateProgress = new Progress<AutoUpdateProgress>(
                progress =>
                {
                    switch (progress.Stage)
                    {
                        case AutoUpdateStage.Checking:
                            splash.SetStatus("Checking for updatesâ€¦");
                            splash.SetIndeterminateProgress();
                            break;
                        case AutoUpdateStage.Downloading:
                            splash.SetStatus(
                                string.IsNullOrWhiteSpace(progress.Version)
                                    ? "Downloading updateâ€¦"
                                    : $"Downloading LlamaMail {progress.Version}â€¦");
                            splash.SetDownloadProgress(
                                progress.Percentage,
                                progress.DownloadedBytes,
                                progress.TotalBytes);
                            break;
                        case AutoUpdateStage.Ready:
                            splash.SetStatus("Update ready to installâ€¦");
                            splash.SetDownloadProgress(
                                100,
                                progress.TotalBytes,
                                progress.TotalBytes);
                            break;
                    }
                });
            var updateResult =
                await _services.AutoUpdates.CheckAsync(updateProgress);
            if (_services.Settings.Current.AutoUpdateEnabled &&
                updateResult.Result == AutoUpdateResult.Available)
            {
                updateResult =
                    await _services.AutoUpdates.DownloadAvailableAsync(
                        updateProgress);
            }
            if (_services.Settings.Current.AutoUpdateEnabled &&
                updateResult.Result == AutoUpdateResult.ReadyToApply)
            {
                splash.SetStatus("Installing update and restartingâ€¦");
                await viewModel.FlushPendingSettingsAsync();
                _isQuitting = true;
                _services.AutoUpdates.ApplyAndRestart();
                return;
            }

            UpdateTrayMenuState(viewModel);
            viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.HasAccounts))
                    UpdateTrayMenuState(viewModel);
                if (args.PropertyName ==
                    nameof(MainViewModel.TotalUnreadCount))
                    UpdateUnreadBadges(viewModel);
            };

            splash.SetStatus(
                viewModel.HasAccounts
                    ? "Opening your mailbox…"
                    : "Preparing account setup…");
            _mainWindow = new MainWindow
            {
                DataContext = viewModel
            };
            _mainWindow.PrepareForLoadedServices(_services);
            desktop.MainWindow = _mainWindow;
            UpdateUnreadBadges(viewModel);
            _mainWindow.Show();
            splash.Close();
            _splashWindow = null;
            Dispatcher.UIThread.Post(
                () =>
                {
                    _services.MailMonitor.Start();
                    _services.DavMonitor.Start();
                },
                DispatcherPriority.Background);

            if (!viewModel.HasAccounts && viewModel.OnboardingCompleted)
                Dispatcher.UIThread.Post(() => _ = _mainWindow.PromptForAccountAsync());

            if (!_services.Settings.Current.AutoUpdateEnabled &&
                updateResult.Result is
                    AutoUpdateResult.Available or
                    AutoUpdateResult.ReadyToApply)
            {
                Dispatcher.UIThread.Post(
                    () => _ = PromptForUpdateAsync(
                        viewModel,
                        updateResult));
            }
        }
        catch (Exception exception)
        {
            _services.Logs.Write("APP", "error", "startup", exception.ToString());
            splash.SetStatus($"LlamaMail could not start: {exception.Message}");
        }
    }

    private async Task PromptForUpdateAsync(
        MainViewModel viewModel,
        AutoUpdateCheckResult update)
    {
        if (_services is null || _mainWindow is null)
            return;
        var dialog = new UpdateAvailableWindow(
            _services.AutoUpdates,
            update,
            async () =>
            {
                await viewModel.FlushPendingSettingsAsync();
                _isQuitting = true;
            });
        await dialog.ShowDialog<bool>(_mainWindow);
    }

    private void TrayIcon_Clicked(object? sender, EventArgs e) => ShowMainWindow();

    private void TrayShow_Click(object? sender, EventArgs e) => ShowMainWindow();

    private async void TrayCompose_Click(object? sender, EventArgs e)
    {
        ShowMainWindow();
        if (_mainWindow?.DataContext is not MainViewModel { HasAccounts: true })
            return;

        await _mainWindow.ComposeFromTrayAsync();
    }

    private void UpdateTrayMenuState(MainViewModel viewModel)
    {
        if (_trayComposeMenuItem is not null)
            _trayComposeMenuItem.IsEnabled = viewModel.HasAccounts;
    }

    private void UpdateUnreadBadges(MainViewModel viewModel)
    {
        var unread = viewModel.TotalUnreadCount;
        if (_trayIcon is not null)
        {
            _trayIcon.Icon = _unreadBadgeIcons.Create(
                "/Assets/LlamaMailTray.ico",
                unread);
            _trayIcon.ToolTipText = unread > 0
                ? $"LlamaMail - {unread} unread"
                : "LlamaMail";
        }

        if (_mainWindow is not null)
        {
            _mainWindow.Icon = _unreadBadgeIcons.Create(
                "/Assets/LlamaMail.ico",
                unread);
        }
    }

    private NativeMenuItem? FindTrayMenuItem(string header)
    {
        var trayIcons = TrayIcon.GetIcons(this);
        if (trayIcons is null)
            return null;

        foreach (var trayIcon in trayIcons)
        {
            if (trayIcon.Menu is null)
                continue;
            foreach (var item in trayIcon.Menu.Items)
            {
                if (item is NativeMenuItem menuItem &&
                    string.Equals(menuItem.Header, header, StringComparison.Ordinal))
                    return menuItem;
            }
        }

        return null;
    }

    private async void TraySync_Click(object? sender, EventArgs e)
    {
        if (_mainWindow is not null)
            await _mainWindow.SyncFromTrayAsync();
    }

    private void TrayMail_Click(object? sender, EventArgs e)
    {
        ShowMainWindow();
        _mainWindow?.ShowMailFromTray();
    }

    private async void TrayContacts_Click(object? sender, EventArgs e)
    {
        ShowMainWindow();
        if (_mainWindow is not null)
            await _mainWindow.ShowContactsFromTrayAsync();
    }

    private async void TrayCalendar_Click(object? sender, EventArgs e)
    {
        ShowMainWindow();
        if (_mainWindow is not null)
            await _mainWindow.ShowCalendarFromTrayAsync();
    }

    private void TraySettings_Click(object? sender, EventArgs e)
    {
        ShowMainWindow();
        _mainWindow?.ShowSettingsFromTray();
    }

    private void ConfigureTrayMenuIcons()
    {
        SetTrayMenuIcon("Show LlamaMail", LucideIconKind.PanelTopOpen);
        SetTrayMenuIcon("Compose email", LucideIconKind.SquarePen);
        SetTrayMenuIcon("Synchronize mail", LucideIconKind.RefreshCw);
        SetTrayMenuIcon("Mail", LucideIconKind.Mail);
        SetTrayMenuIcon("Contacts", LucideIconKind.Users);
        SetTrayMenuIcon("Calendar", LucideIconKind.CalendarDays);
        SetTrayMenuIcon("Settings", LucideIconKind.Settings);
        SetTrayMenuIcon("Quit LlamaMail", LucideIconKind.LogOut);
    }

    private void SetTrayMenuIcon(string header, LucideIconKind kind)
    {
        var menuItem = FindTrayMenuItem(header);
        if (menuItem is null)
            return;

        const double iconSize = 16;
        var icon = new LucideIcon
        {
            Kind = kind,
            Size = iconSize,
            Width = iconSize,
            Height = iconSize,
            StrokeWidth = 1.8,
            Foreground = new SolidColorBrush(Color.Parse("#6F9CC8"))
        };
        icon.Measure(new Size(iconSize, iconSize));
        icon.Arrange(new Rect(0, 0, iconSize, iconSize));

        var bitmap = new RenderTargetBitmap(
            new PixelSize((int)iconSize, (int)iconSize),
            new Vector(96, 96));
        bitmap.Render(icon);
        menuItem.Icon = bitmap;
    }

    private void TrayQuit_Click(object? sender, EventArgs e)
    {
        _isQuitting = true;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
            return;

        if (!_mainWindow.IsVisible)
            _mainWindow.Show();
        if (_mainWindow.WindowState == Avalonia.Controls.WindowState.Minimized)
            _mainWindow.WindowState = Avalonia.Controls.WindowState.Normal;
        _mainWindow.Activate();
    }

    internal void ActivateMainWindow() => ShowMainWindow();
}
