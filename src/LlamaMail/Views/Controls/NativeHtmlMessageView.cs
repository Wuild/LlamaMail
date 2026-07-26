using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace LlamaMail.Views.Controls;

public sealed class HistoryNavigationRequestedEventArgs(bool forward) : EventArgs
{
    public bool Forward { get; } = forward;
}

/// <summary>
/// Cross-platform email body renderer backed by Avalonia's NativeWebView.
/// Avalonia selects WebView2 on Windows, WKWebView on Apple platforms, and
/// the off-screen WPE WebKit adapter on Linux.
/// </summary>
public sealed class NativeHtmlMessageView : NativeWebView
{
    private static readonly string WebViewUserDataFolder = CreateWebViewUserDataFolder();
    private static readonly string MessageDocumentFolder = CreateMessageDocumentFolder();

    public static readonly StyledProperty<string?> HtmlProperty =
        AvaloniaProperty.Register<NativeHtmlMessageView, string?>(nameof(Html));

    public static readonly StyledProperty<string?> PlainTextProperty =
        AvaloniaProperty.Register<NativeHtmlMessageView, string?>(nameof(PlainText));

    public static readonly StyledProperty<bool> AllowRemoteImagesProperty =
        AvaloniaProperty.Register<NativeHtmlMessageView, bool>(nameof(AllowRemoteImages));

    public static readonly DirectProperty<NativeHtmlMessageView, bool> IsDocumentLoadingProperty =
        AvaloniaProperty.RegisterDirect<NativeHtmlMessageView, bool>(
            nameof(IsDocumentLoading),
            view => view.IsDocumentLoading);

    private bool _adapterReady;
    private bool _renderPending;
    private bool _navigationInProgress;
    private bool _renderDirty = true;
    private bool _isDocumentLoading;
    private long _navigationRevision;
    private string? _activeDocumentPath;
    private string? _pendingDocumentPath;
    private readonly ContextMenu _messageContextMenu;

    public event EventHandler? PrintRequested;
    public event EventHandler<HistoryNavigationRequestedEventArgs>? HistoryNavigationRequested;

    static NativeHtmlMessageView()
    {
        HtmlProperty.Changed.AddClassHandler<NativeHtmlMessageView>((view, _) => view.QueueRender());
        PlainTextProperty.Changed.AddClassHandler<NativeHtmlMessageView>((view, _) => view.QueueRender());
        AllowRemoteImagesProperty.Changed.AddClassHandler<NativeHtmlMessageView>((view, _) => view.QueueRender());
    }

    public NativeHtmlMessageView()
    {
        Background = Brushes.White;
        _messageContextMenu = CreateMessageContextMenu();
        EnvironmentRequested += OnEnvironmentRequested;
        AdapterCreated += OnAdapterCreated;
        AdapterDestroyed += OnAdapterDestroyed;
        NavigationCompleted += OnNavigationCompleted;
        NavigationStarted += OnNavigationStarted;
        NewWindowRequested += OnNewWindowRequested;
        WebMessageReceived += OnWebMessageReceived;
    }

    private ContextMenu CreateMessageContextMenu()
    {
        var copy = new MenuItem { Header = "Copy" };
        copy.Click += (_, _) => TryGetCommandManager()?.Copy();
        var selectAll = new MenuItem { Header = "Select all" };
        selectAll.Click += (_, _) => TryGetCommandManager()?.SelectAll();
        var print = new MenuItem { Header = "Print…" };
        print.Click += (_, _) => PrintRequested?.Invoke(this, EventArgs.Empty);
        return new ContextMenu
        {
            ItemsSource = new Control[]
            {
                copy,
                selectAll,
                new Separator(),
                print
            }
        };
    }

    public string? Html
    {
        get => GetValue(HtmlProperty);
        set => SetValue(HtmlProperty, value);
    }

    public string? PlainText
    {
        get => GetValue(PlainTextProperty);
        set => SetValue(PlainTextProperty, value);
    }

    public bool AllowRemoteImages
    {
        get => GetValue(AllowRemoteImagesProperty);
        set => SetValue(AllowRemoteImagesProperty, value);
    }

    public bool IsDocumentLoading
    {
        get => _isDocumentLoading;
        private set => SetAndRaise(
            IsDocumentLoadingProperty,
            ref _isDocumentLoading,
            value);
    }

    public bool TryShowStyledPrintUi()
    {
        if (OperatingSystem.IsLinux() ||
            !_adapterReady ||
            _navigationInProgress ||
            string.IsNullOrWhiteSpace(Html) &&
            string.IsNullOrWhiteSpace(PlainText))
            return false;

        ShowPrintUI();
        return true;
    }

    private void OnEnvironmentRequested(
        object? sender,
        WebViewEnvironmentRequestedEventArgs e)
    {
        e.EnableDevTools = false;

        // WebView2's default is derived from the executable location. That is
        // not necessarily writable (for example after installation or from
        // some IDE launch contexts), and WebView2 then fails with E_ACCESSDENIED.
        if (e is WindowsWebView2EnvironmentRequestedEventArgs webView2)
        {
            webView2.UserDataFolder = WebViewUserDataFolder;
            webView2.ProfileName = "LlamaMail";
        }
        else if (e is LinuxWpeWebViewEnvironmentRequestedEventArgs linux)
        {
            linux.PreferWebKitGtkInstead = string.Equals(
                Environment.GetEnvironmentVariable(
                    "LLAMAMAIL_PREFER_WEBKITGTK"),
                "1",
                StringComparison.Ordinal);
        }
    }

    private static string CreateWebViewUserDataFolder()
    {
        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        var folder = Path.Combine(localAppData, "LlamaMail", "WebView2");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string CreateMessageDocumentFolder()
    {
        var folder = Path.Combine(
            Path.GetTempPath(),
            "LlamaMail",
            "MessageDocuments");
        Directory.CreateDirectory(folder);

        foreach (var staleDocument in Directory.EnumerateFiles(folder, "*.html"))
        {
            try
            {
                File.Delete(staleDocument);
            }
            catch
            {
                // A previous WebView process may still be releasing the file.
            }
        }

        return folder;
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        _adapterReady = true;
        QueueRender();
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        _adapterReady = false;
        _navigationInProgress = false;
        IsDocumentLoading = false;
    }

    private async void OnNavigationCompleted(
        object? sender,
        WebViewNavigationCompletedEventArgs e)
    {
        _navigationInProgress = false;
        Interlocked.Increment(ref _navigationRevision);
        IsDocumentLoading = false;
        DeleteDocument(_activeDocumentPath);
        _activeDocumentPath = _pendingDocumentPath;
        _pendingDocumentPath = null;
        try
        {
            await InvokeScript(
                """
                (() => {
                  if (window.__llamaMailContextMenuInstalled) return;
                  window.__llamaMailContextMenuInstalled = true;
                  document.addEventListener('contextmenu', event => {
                    event.preventDefault();
                    event.stopPropagation();
                    const x = Math.round(event.clientX);
                    const y = Math.round(event.clientY);
                    invokeCSharpAction(`llamamail:context-menu:${x}:${y}`);
                  }, true);
                  document.addEventListener('mousedown', event => {
                    if (event.button !== 3 && event.button !== 4) return;
                    event.preventDefault();
                    event.stopPropagation();
                    invokeCSharpAction(
                      event.button === 3
                        ? 'llamamail:history:back'
                        : 'llamamail:history:forward');
                  }, true);
                  document.addEventListener('mouseup', event => {
                    if (event.button !== 3 && event.button !== 4) return;
                    event.preventDefault();
                    event.stopPropagation();
                  }, true);
                })();
                """);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Could not install the email context menu: {exception}");
        }
        finally
        {
            if (_renderDirty)
                QueueRender();
        }
    }

    private void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        const string contextMenuPrefix = "llamamail:context-menu:";
        const string historyPrefix = "llamamail:history:";
        var message = e.Body?.Trim('"');
        if (message is null)
            return;

        if (message.StartsWith(historyPrefix, StringComparison.Ordinal))
        {
            var direction = message[historyPrefix.Length..];
            if (direction is "back" or "forward")
            {
                HistoryNavigationRequested?.Invoke(
                    this,
                    new HistoryNavigationRequestedEventArgs(
                        direction == "forward"));
            }
            return;
        }

        if (!message.StartsWith(contextMenuPrefix, StringComparison.Ordinal))
            return;

        var coordinates = message[contextMenuPrefix.Length..].Split(':');
        if (coordinates.Length != 2 ||
            !double.TryParse(
                coordinates[0],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var x) ||
            !double.TryParse(
                coordinates[1],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var y))
            return;

        Dispatcher.UIThread.Post(() =>
        {
            _messageContextMenu.Close();
            _messageContextMenu.Placement = PlacementMode.AnchorAndGravity;
            _messageContextMenu.PlacementTarget = this;
            _messageContextMenu.PlacementRect = new Rect(
                Math.Clamp(x, 0, Bounds.Width),
                Math.Clamp(y, 0, Bounds.Height),
                1,
                1);
            _messageContextMenu.PlacementAnchor = PopupAnchor.TopLeft;
            _messageContextMenu.PlacementGravity = PopupGravity.BottomRight;
            _messageContextMenu.Open(this);
        }, DispatcherPriority.Input);
    }

    private void QueueRender()
    {
        _renderDirty = true;
        if (_renderPending)
            return;

        _renderPending = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _renderPending = false;
            if (!_adapterReady || _navigationInProgress || !_renderDirty)
                return;

            // Loading is represented by a native Avalonia surface. Do not
            // navigate the browser until an actual message body exists.
            if (string.IsNullOrWhiteSpace(Html) &&
                string.IsNullOrWhiteSpace(PlainText))
            {
                IsDocumentLoading = false;
                return;
            }

            _renderDirty = false;
            var html = string.IsNullOrWhiteSpace(Html)
                ? CreatePlainTextDocument(PlainText)
                : ApplySecureReadingSurface(Html, AllowRemoteImages);

            try
            {
                IsDocumentLoading = true;
                _navigationInProgress = true;
                var navigationRevision =
                    Interlocked.Increment(ref _navigationRevision);
                _ = NavigateDocumentAsync(html, navigationRevision);
            }
            catch (Exception exception)
            {
                _navigationInProgress = false;
                _renderDirty = true;
                IsDocumentLoading = false;
                Debug.WriteLine($"NativeWebView rendering failed: {exception}");
            }
        });
    }

    private async Task NavigateDocumentAsync(
        string html,
        long navigationRevision)
    {
        var documentPath = Path.Combine(
            MessageDocumentFolder,
            $"message-{Guid.NewGuid():N}.html");
        try
        {
            await File.WriteAllTextAsync(
                    documentPath,
                    html,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _navigationInProgress = false;
                IsDocumentLoading = false;
                Debug.WriteLine(
                    $"Could not prepare the email document: {exception}");
            });
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_navigationInProgress ||
                Interlocked.Read(ref _navigationRevision) != navigationRevision ||
                _renderDirty)
            {
                DeleteDocument(documentPath);
                _navigationInProgress = false;
                if (_renderDirty)
                    QueueRender();
                return;
            }

            try
            {
                _pendingDocumentPath = documentPath;
                Navigate(new Uri(
                    Path.GetFullPath(documentPath),
                    UriKind.Absolute));
                _ = ReleaseNavigationGateAsync(navigationRevision);
            }
            catch (Exception exception)
            {
                DeleteDocument(documentPath);
                _pendingDocumentPath = null;
                _navigationInProgress = false;
                IsDocumentLoading = false;
                Debug.WriteLine(
                    $"NativeWebView file navigation failed: {exception}");
            }
        });
    }

    private async Task ReleaseNavigationGateAsync(long navigationRevision)
    {
        await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!_navigationInProgress ||
                    Interlocked.Read(ref _navigationRevision) !=
                    navigationRevision)
                    return;

                _navigationInProgress = false;
                IsDocumentLoading = false;
                if (_renderDirty)
                    QueueRender();
            },
            DispatcherPriority.Background);
    }

    private static void DeleteDocument(string? documentPath)
    {
        if (string.IsNullOrWhiteSpace(documentPath))
            return;

        try
        {
            File.Delete(documentPath);
        }
        catch
        {
            // The native browser can hold the file briefly after navigation.
        }
    }

    private static string CreatePlainTextDocument(string? text)
    {
        var encoded = WebUtility.HtmlEncode(text ?? "");
        return ApplySecureReadingSurface(
            $"""
             <div style="margin:14px 12px; white-space:pre-wrap; overflow-wrap:anywhere;
                         font:14px/1.5 'Segoe UI',sans-serif;">{encoded}</div>
             """,
            allowRemoteImages: false);
    }

    private static string ApplySecureReadingSurface(string html, bool allowRemoteImages)
    {
        var imageSources = allowRemoteImages
            ? "img-src http: https: data: blob:;"
            : "img-src data: blob:;";
        var readingSurface =
            $$"""
             <meta name="color-scheme" content="light">
             <meta http-equiv="Content-Security-Policy"
                   content="default-src 'none'; {{imageSources}} style-src 'unsafe-inline'; font-src data:;">
             <style id="llamamail-reading-surface">
               :root { color-scheme: light !important; }
               html, body { background-color: #ffffff !important; }
               body { color: #111111 !important; }
               @page { margin: 14mm; }
               @media print {
                 html, body {
                   min-height: auto !important;
                   overflow: visible !important;
                   -webkit-print-color-adjust: exact;
                   print-color-adjust: exact;
                 }
                 img, svg, table, blockquote {
                   break-inside: avoid;
                   page-break-inside: avoid;
                 }
                 img, svg, table {
                   max-width: 100% !important;
                 }
               }
             </style>
             """;

        var headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (headEnd >= 0)
            return html.Insert(headEnd, readingSurface);

        var htmlStart = html.IndexOf("<html", StringComparison.OrdinalIgnoreCase);
        var htmlStartEnd = htmlStart >= 0 ? html.IndexOf('>', htmlStart) : -1;
        if (htmlStartEnd >= 0)
            return html.Insert(htmlStartEnd + 1, $"<head>{readingSurface}</head>");

        return $"<!doctype html><html><head>{readingSurface}</head><body>{html}</body></html>";
    }

    private void OnNavigationStarted(
        object? sender,
        WebViewNavigationStartingEventArgs e)
    {
        if (e.Request is null)
            return;

        if (IsInternalNavigation(e.Request))
        {
            // Generated message documents are navigated only by QueueRender.
            // Reject WebView's own back/forward history so mouse buttons 4/5
            // cannot diverge from LlamaMail's application history.
            if (e.Request.IsFile && !_navigationInProgress)
                e.Cancel = true;
            return;
        }

        e.Cancel = true;
        OpenExternal(e.Request);
    }

    private void OnNewWindowRequested(
        object? sender,
        WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.Request is not null)
            OpenExternal(e.Request);
    }

    private static bool IsInternalNavigation(Uri uri)
    {
        if (uri.Scheme is "about" or "data")
            return true;

        if (!uri.IsFile)
            return false;

        var documentRoot = Path.GetFullPath(MessageDocumentFolder)
            .TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar;
        var localPath = Path.GetFullPath(uri.LocalPath);
        return localPath.StartsWith(
            documentRoot,
            StringComparison.OrdinalIgnoreCase);
    }

    private static void OpenExternal(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https" or "mailto"))
            return;

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
