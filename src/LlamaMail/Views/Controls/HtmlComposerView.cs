using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace LlamaMail.Views.Controls;

/// <summary>
/// Editable HTML surface used by the composer. The toolbar remains native
/// Avalonia UI; this control owns only the editable document and returns both
/// the authored HTML and its plain-text alternative.
/// </summary>
public sealed class HtmlComposerView : NativeWebView
{
    private static readonly Uri ComposerBaseUri = new("https://compose.llamamail.invalid/");
    private static readonly JsonSerializerOptions WebMessageJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
    private bool _adapterReady;
    private bool _navigationPending;
    private string _initialHtml = "";
    private int _contentRevision;
    private bool _spellcheckEnabled = true;
    private string _spellcheckLanguage = CultureInfo.CurrentUICulture.Name;
    private TaskCompletionSource? _pendingPublish;

    public string Html { get; private set; } = "";
    public string PlainText { get; private set; } = "";

    public event EventHandler? ContentChanged;
    public event EventHandler<EditorFormatState>? FormatStateChanged;

    public HtmlComposerView()
    {
        Background = Brushes.White;
        EnvironmentRequested += OnEnvironmentRequested;
        AdapterCreated += (_, _) =>
        {
            _adapterReady = true;
            QueueNavigation();
        };
        AdapterDestroyed += (_, _) => _adapterReady = false;
        WebMessageReceived += OnWebMessageReceived;
        NavigationStarted += OnNavigationStarted;
    }

    public void SetContent(string? html, string? plainText = null)
    {
        _contentRevision++;
        _initialHtml = string.IsNullOrWhiteSpace(html)
            ? PlainTextToHtml(plainText ?? "")
            : html;
        Html = _initialHtml;
        PlainText = plainText ?? "";
        QueueNavigation();
    }

    public void ConfigureSpellcheck(bool enabled, string? language)
    {
        _spellcheckEnabled = enabled;
        _spellcheckLanguage = string.IsNullOrWhiteSpace(language)
            ? CultureInfo.CurrentUICulture.Name
            : language;
        QueueNavigation();
    }

    public Task FormatAsync(string command, string? value = null) =>
        RunEditorScriptAsync(
            $"window.llamaEditor?.format({JsonSerializer.Serialize(command)}, {JsonSerializer.Serialize(value)});");

    public Task InsertEmojiAsync(string emoji) =>
        RunEditorScriptAsync(
            $"window.llamaEditor?.insertText({JsonSerializer.Serialize(emoji)});");

    public Task InsertImageAsync(string dataUrl, string altText) =>
        RunEditorScriptAsync(
            $"window.llamaEditor?.insertImage({JsonSerializer.Serialize(dataUrl)}, {JsonSerializer.Serialize(altText)});");

    public Task UndoAsync() => FormatAsync("undo");
    public Task RedoAsync() => FormatAsync("redo");

    public async Task FlushAsync()
    {
        if (!_adapterReady)
            return;
        var completion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPublish = completion;
        await RunEditorScriptAsync("window.llamaEditor?.publish();");
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private async Task RunEditorScriptAsync(string script)
    {
        if (!_adapterReady)
            return;
        try
        {
            await InvokeScript(script);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Composer script failed: {exception}");
        }
    }

    private void QueueNavigation()
    {
        if (_navigationPending)
            return;
        _navigationPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _navigationPending = false;
            if (!_adapterReady)
                return;
            NavigateToString(
                CreateEditorDocument(
                    _initialHtml,
                    _spellcheckEnabled,
                    _spellcheckLanguage,
                    _contentRevision),
                ComposerBaseUri);
        }, DispatcherPriority.Background);
    }

    private void OnEnvironmentRequested(
        object? sender,
        WebViewEnvironmentRequestedEventArgs e)
    {
        e.EnableDevTools = false;
        if (e is WindowsWebView2EnvironmentRequestedEventArgs webView2)
        {
            var localAppData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            var folder = Path.Combine(localAppData, "LlamaMail", "WebView2");
            Directory.CreateDirectory(folder);
            webView2.UserDataFolder = folder;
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

    private void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        var message = e.Body?.Trim('"');
        if (message is null)
            return;
        try
        {
            const string composePrefix = "llamamail:compose:";
            const string formatPrefix = "llamamail:format:";
            if (message.StartsWith(composePrefix, StringComparison.Ordinal))
            {
                var json = Uri.UnescapeDataString(message[composePrefix.Length..]);
                var state = JsonSerializer.Deserialize<EditorState>(
                    json,
                    WebMessageJsonOptions);
                if (state is null || state.Revision != _contentRevision)
                    return;
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        Html = state.Html ?? "";
                        PlainText = state.Text ?? "";
                        _pendingPublish?.TrySetResult();
                        _pendingPublish = null;
                        ContentChanged?.Invoke(this, EventArgs.Empty);
                    },
                    DispatcherPriority.Input);
            }
            else if (message.StartsWith(formatPrefix, StringComparison.Ordinal))
            {
                var json = Uri.UnescapeDataString(message[formatPrefix.Length..]);
                var state = JsonSerializer.Deserialize<EditorFormatState>(
                    json,
                    WebMessageJsonOptions);
                if (state is not null)
                {
                    Dispatcher.UIThread.Post(
                        () => FormatStateChanged?.Invoke(this, state),
                        DispatcherPriority.Input);
                }
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Could not read composer state: {exception}");
        }
    }

    private void OnNavigationStarted(
        object? sender,
        WebViewNavigationStartingEventArgs e)
    {
        if (e.Request is null ||
            e.Request.Scheme is "about" or "data" ||
            e.Request.Host.Equals(ComposerBaseUri.Host, StringComparison.OrdinalIgnoreCase))
            return;
        e.Cancel = true;
        if (e.Request.Scheme is "http" or "https" or "mailto")
            Process.Start(new ProcessStartInfo(e.Request.AbsoluteUri) { UseShellExecute = true });
    }

    private static string PlainTextToHtml(string text)
    {
        var encoded = System.Net.WebUtility.HtmlEncode(text)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        return string.Join(
            "",
            encoded.Split('\n').Select(line => $"<p>{(line.Length == 0 ? "<br>" : line)}</p>"));
    }

    private static string CreateEditorDocument(
        string initialHtml,
        bool spellcheckEnabled,
        string spellcheckLanguage,
        int contentRevision)
    {
        var serializedInitialHtml = JsonSerializer.Serialize(initialHtml);
        var encodedLanguage = System.Net.WebUtility.HtmlEncode(spellcheckLanguage);
        var spellcheckValue = spellcheckEnabled ? "true" : "false";
        return
            $$"""
              <!doctype html>
              <html lang="{{encodedLanguage}}">
              <head>
                <meta charset="utf-8">
                <meta http-equiv="content-language" content="{{encodedLanguage}}">
                <meta name="color-scheme" content="light">
                <meta http-equiv="Content-Security-Policy"
                      content="default-src 'none'; img-src data: blob:; style-src 'unsafe-inline'; script-src 'unsafe-inline';">
                <style>
                  :root { color-scheme: light; }
                  html, body { width:100%; height:100%; margin:0; background:#fff; color:#111; }
                  body { box-sizing:border-box; font:15px/1.55 "Segoe UI", Inter, sans-serif; }
                  #editor {
                    box-sizing:border-box; min-height:100%; padding:20px 24px 50px;
                    outline:none; overflow-wrap:anywhere; caret-color:#157fd1;
                  }
                  #editor:empty::before { content:"Write your message…"; color:#7c8491; pointer-events:none; }
                  p { margin:0 0 12px; }
                  h1 { margin:0 0 12px; font-size:28px; line-height:1.25; }
                  h2 { margin:0 0 12px; font-size:23px; line-height:1.3; }
                  blockquote { margin:0 0 12px; padding-left:12px; border-left:3px solid #aeb7c4; color:#586273; }
                  ul, ol { margin:0 0 12px 24px; padding:0; }
                  li { margin:0 0 5px; }
                  pre { margin:0 0 12px; padding:10px 12px; border-radius:6px; background:#eef1f5;
                        white-space:pre-wrap; font:13px/1.5 Consolas, monospace; }
                  a { color:#176eb5; text-decoration:underline; }
                  img { display:block; max-width:100%; height:auto; margin:8px 0 12px; }
                  img.llama-selected-image {
                    outline:2px solid #157fd1; outline-offset:2px;
                  }
                  #image-tools {
                    position:fixed; display:none; align-items:center; gap:3px; z-index:10000;
                    padding:4px; border:1px solid #b9c3cf; border-radius:6px;
                    background:#fff; box-shadow:0 5px 18px rgba(26,35,48,.24);
                    font:12px/1 "Segoe UI",sans-serif; user-select:none;
                  }
                  #image-tools.visible { display:flex; }
                  #image-tools button {
                    height:27px; min-width:31px; padding:0 7px; border:0; border-radius:4px;
                    background:transparent; color:#263243; font:inherit; cursor:pointer;
                  }
                  #image-tools button:hover { background:#e7f1fa; color:#075f9f; }
                  #image-tools button.danger:hover { background:#fde8ea; color:#b4232f; }
                  #image-resize-handle {
                    position:fixed; display:none; z-index:10001; width:13px; height:13px;
                    box-sizing:border-box; border:2px solid #fff; border-radius:50%;
                    background:#157fd1; box-shadow:0 0 0 1px #157fd1;
                    cursor:nwse-resize; touch-action:none;
                  }
                  #image-resize-handle.visible { display:block; }
                  hr { border:0; border-top:1px solid #cfd5dd; margin:18px 0; }
                  ::selection { background:#acd7fa; color:#111; }
                </style>
              </head>
              <body>
                <div id="editor"
                     contenteditable="true"
                     spellcheck="{{spellcheckValue}}"
                     lang="{{encodedLanguage}}"></div>
                <div id="image-tools" contenteditable="false">
                  <button type="button" data-image-width="25%">25%</button>
                  <button type="button" data-image-width="50%">50%</button>
                  <button type="button" data-image-width="75%">75%</button>
                  <button type="button" data-image-width="100%">100%</button>
                  <button type="button" data-image-width="auto">Original</button>
                  <button type="button" class="danger" data-image-remove>Remove</button>
                </div>
                <div id="image-resize-handle" contenteditable="false"
                     title="Drag to resize"></div>
                <script>
                  (() => {
                    const editor = document.getElementById('editor');
                    const imageTools = document.getElementById('image-tools');
                    const imageResizeHandle = document.getElementById('image-resize-handle');
                    editor.innerHTML = {{serializedInitialHtml}};
                    let savedRange = null;
                    let selectedImage = null;
                    let resizeState = null;
                    let formatPublishPending = false;
                    const publishFormatState = () => {
                      if (formatPublishPending) return;
                      formatPublishPending = true;
                      requestAnimationFrame(() => {
                        formatPublishPending = false;
                        const active = [];
                        const states = {
                          bold:'bold', italic:'italic', underline:'underline',
                          strike:'strikeThrough', bullet:'insertUnorderedList',
                          numbered:'insertOrderedList'
                        };
                        Object.entries(states).forEach(([name, command]) => {
                          try {
                            if (document.queryCommandState(command)) active.push(name);
                          } catch {}
                        });
                        let block = '';
                        try {
                          block = String(document.queryCommandValue('formatBlock') || '')
                            .replace(/[<>]/g, '').toLowerCase();
                        } catch {}
                        const blocks = {
                          h1:'h1', h2:'h2', blockquote:'quote', pre:'code'
                        };
                        if (blocks[block]) active.push(blocks[block]);
                        let highlight = '';
                        try {
                          highlight = String(document.queryCommandValue('hiliteColor') || '');
                        } catch {}
                        if (highlight && highlight !== 'transparent' &&
                            highlight !== 'rgba(0, 0, 0, 0)')
                          active.push('highlight');
                        const payload = JSON.stringify({ activeCommands: active });
                        invokeCSharpAction(
                          'llamamail:format:' + encodeURIComponent(payload));
                      });
                    };
                    document.addEventListener('selectionchange', () => {
                      const selection = document.getSelection();
                      if (!selection || selection.rangeCount === 0) return;
                      const range = selection.getRangeAt(0);
                      if (editor.contains(range.commonAncestorContainer)) {
                        savedRange = range.cloneRange();
                        publishFormatState();
                      }
                    });
                    const addStyle = (element, style) => {
                      const existing = element.getAttribute('style') || '';
                      element.setAttribute('style', existing ? `${existing};${style}` : style);
                    };
                    const emailHtml = () => {
                      const clone = editor.cloneNode(true);
                      clone.removeAttribute('id');
                      clone.removeAttribute('contenteditable');
                      clone.querySelectorAll('img').forEach(el => {
                        el.classList.remove('llama-selected-image');
                        if (!el.className) el.removeAttribute('class');
                      });
                      clone.querySelectorAll('p').forEach(el =>
                        addStyle(el, 'margin:0 0 12px 0;line-height:1.55'));
                      clone.querySelectorAll('h1').forEach(el =>
                        addStyle(el, 'margin:0 0 12px 0;font-size:28px;line-height:1.25'));
                      clone.querySelectorAll('h2').forEach(el =>
                        addStyle(el, 'margin:0 0 12px 0;font-size:23px;line-height:1.3'));
                      clone.querySelectorAll('blockquote').forEach(el =>
                        addStyle(el, 'margin:0 0 12px 0;padding-left:12px;border-left:3px solid #aeb7c4;color:#586273'));
                      clone.querySelectorAll('ul,ol').forEach(el =>
                        addStyle(el, 'margin:0 0 12px 24px;padding:0'));
                      clone.querySelectorAll('li').forEach(el =>
                        addStyle(el, 'margin:0 0 5px 0'));
                      clone.querySelectorAll('pre').forEach(el =>
                        addStyle(el, 'margin:0 0 12px 0;padding:10px 12px;border-radius:6px;background:#eef1f5;white-space:pre-wrap;font:13px/1.5 Consolas,monospace'));
                      clone.querySelectorAll('a').forEach(el =>
                        addStyle(el, 'color:#176eb5;text-decoration:underline'));
                      clone.querySelectorAll('img').forEach(el =>
                        addStyle(el, 'display:block;max-width:100%;height:auto;margin:8px 0 12px'));
                      clone.querySelectorAll('hr').forEach(el =>
                        addStyle(el, 'border:0;border-top:1px solid #cfd5dd;margin:18px 0'));
                      return clone.innerHTML;
                    };
                    const post = () => {
                      const payload = JSON.stringify({
                        revision: {{contentRevision}},
                        html: emailHtml(),
                        text: editor.innerText || ''
                      });
                      invokeCSharpAction('llamamail:compose:' + encodeURIComponent(payload));
                    };
                    const restoreSelection = range => {
                      editor.focus({preventScroll:true});
                      if (range) {
                        const selection = document.getSelection();
                        selection.removeAllRanges();
                        selection.addRange(range);
                      }
                    };
                    const command = (name, value) => {
                      const range = savedRange?.cloneRange() || null;
                      restoreSelection(range);
                      requestAnimationFrame(() => {
                        restoreSelection(range);
                        document.execCommand(name, false, value ?? null);
                        const selection = document.getSelection();
                        if (selection?.rangeCount)
                          savedRange = selection.getRangeAt(0).cloneRange();
                        post();
                        publishFormatState();
                      });
                    };
                    const positionImageControls = () => {
                      if (!selectedImage || !selectedImage.isConnected) {
                        imageTools.classList.remove('visible');
                        imageResizeHandle.classList.remove('visible');
                        return;
                      }
                      const rect = selectedImage.getBoundingClientRect();
                      const toolsWidth = imageTools.offsetWidth || 300;
                      imageTools.style.left =
                        `${Math.max(6, Math.min(innerWidth - toolsWidth - 6, rect.left))}px`;
                      imageTools.style.top =
                        `${Math.max(6, rect.top - imageTools.offsetHeight - 8)}px`;
                      imageResizeHandle.style.left = `${rect.right - 7}px`;
                      imageResizeHandle.style.top = `${rect.bottom - 7}px`;
                    };
                    const selectImage = image => {
                      if (selectedImage === image) {
                        positionImageControls();
                        return;
                      }
                      selectedImage?.classList.remove('llama-selected-image');
                      selectedImage = image;
                      if (!selectedImage) {
                        imageTools.classList.remove('visible');
                        imageResizeHandle.classList.remove('visible');
                        return;
                      }
                      selectedImage.classList.add('llama-selected-image');
                      imageTools.classList.add('visible');
                      imageResizeHandle.classList.add('visible');
                      requestAnimationFrame(positionImageControls);
                    };
                    const setImageWidth = width => {
                      if (!selectedImage) return;
                      if (width === 'auto') {
                        selectedImage.style.removeProperty('width');
                        selectedImage.style.maxWidth = '100%';
                      } else {
                        selectedImage.style.width = width;
                        selectedImage.style.maxWidth = '100%';
                      }
                      selectedImage.style.height = 'auto';
                      positionImageControls();
                      post();
                    };
                    window.llamaEditor = {
                      publish() { post(); },
                      format(name, value) {
                        const map = {
                          bold:'bold', italic:'italic', underline:'underline',
                          strike:'strikeThrough', highlight:'hiliteColor',
                          textColor:'foreColor',
                          bullet:'insertUnorderedList', numbered:'insertOrderedList',
                          removeList:'outdent', undo:'undo', redo:'redo',
                          code:'formatBlock', quote:'formatBlock',
                          h1:'formatBlock', h2:'formatBlock', paragraph:'formatBlock',
                          rule:'insertHorizontalRule'
                        };
                        const mapped = map[name] || name;
                        const mappedValue =
                          name === 'highlight' ? (value || '#fff2a8') :
                          name === 'code' ? 'pre' :
                          name === 'quote' ? 'blockquote' :
                          name === 'h1' ? 'h1' :
                          name === 'h2' ? 'h2' :
                          name === 'paragraph' ? 'p' : value;
                        command(mapped, mappedValue);
                      },
                      insertText(text) { command('insertText', text); },
                      insertImage(src, alt) {
                        const range = savedRange?.cloneRange() || null;
                        restoreSelection(range);
                        requestAnimationFrame(() => {
                          restoreSelection(range);
                          const safeAlt = String(alt || '').replace(/&/g,'&amp;').replace(/"/g,'&quot;');
                          document.execCommand('insertHTML', false,
                            `<img src="${src}" alt="${safeAlt}" style="max-width:100%;height:auto;display:block;margin:8px 0 12px;">`);
                          post();
                        });
                      }
                    };
                    editor.addEventListener('keydown', event => {
                      if (event.key !== 'Enter' || event.shiftKey ||
                          event.ctrlKey || event.altKey || event.metaKey)
                        return;
                      const selection = document.getSelection();
                      if (!selection?.rangeCount) return;
                      const anchor = selection.anchorNode;
                      const element = anchor?.nodeType === Node.ELEMENT_NODE
                        ? anchor
                        : anchor?.parentElement;
                      const quote = element?.closest?.('blockquote');
                      if (!quote || !editor.contains(quote)) return;

                      // A quote is a single rich-text block. Enter continues
                      // with a normal paragraph; Shift+Enter remains available
                      // for a soft line break inside the quote.
                      event.preventDefault();
                      const paragraph = document.createElement('p');
                      paragraph.innerHTML = '<br>';
                      quote.parentNode.insertBefore(paragraph, quote.nextSibling);
                      const range = document.createRange();
                      range.setStart(paragraph, 0);
                      range.collapse(true);
                      selection.removeAllRanges();
                      selection.addRange(range);
                      savedRange = range.cloneRange();
                      post();
                      publishFormatState();
                    });
                    editor.addEventListener('click', event => {
                      const image = event.target instanceof HTMLImageElement
                        ? event.target
                        : null;
                      selectImage(image);
                    });
                    imageTools.addEventListener('pointerdown', event => event.preventDefault());
                    imageTools.addEventListener('click', event => {
                      const button = event.target.closest('button');
                      if (!button || !selectedImage) return;
                      if (button.hasAttribute('data-image-remove')) {
                        const image = selectedImage;
                        selectImage(null);
                        image.remove();
                        post();
                        return;
                      }
                      const width = button.getAttribute('data-image-width');
                      if (width) setImageWidth(width);
                    });
                    imageResizeHandle.addEventListener('pointerdown', event => {
                      if (!selectedImage) return;
                      event.preventDefault();
                      imageResizeHandle.setPointerCapture(event.pointerId);
                      resizeState = {
                        pointerId:event.pointerId,
                        startX:event.clientX,
                        startWidth:selectedImage.getBoundingClientRect().width
                      };
                    });
                    imageResizeHandle.addEventListener('pointermove', event => {
                      if (!resizeState || !selectedImage ||
                          resizeState.pointerId !== event.pointerId) return;
                      const maximum = Math.max(80, editor.clientWidth - 48);
                      const width = Math.max(48,
                        Math.min(maximum, resizeState.startWidth + event.clientX - resizeState.startX));
                      selectedImage.style.width = `${Math.round(width)}px`;
                      selectedImage.style.maxWidth = '100%';
                      selectedImage.style.height = 'auto';
                      positionImageControls();
                    });
                    const finishResize = event => {
                      if (!resizeState || resizeState.pointerId !== event.pointerId) return;
                      resizeState = null;
                      post();
                    };
                    imageResizeHandle.addEventListener('pointerup', finishResize);
                    imageResizeHandle.addEventListener('pointercancel', finishResize);
                    document.addEventListener('keydown', event => {
                      if (!selectedImage || (event.key !== 'Delete' && event.key !== 'Backspace'))
                        return;
                      event.preventDefault();
                      const image = selectedImage;
                      selectImage(null);
                      image.remove();
                      post();
                    });
                    addEventListener('resize', positionImageControls);
                    addEventListener('scroll', positionImageControls, true);
                    const insertImageFile = file => {
                      if (!file || !String(file.type || '').startsWith('image/')) return;
                      const reader = new FileReader();
                      reader.onload = () => {
                        window.llamaEditor.insertImage(
                          String(reader.result || ''),
                          String(file.name || '').replace(/\.[^.]+$/, ''));
                      };
                      reader.readAsDataURL(file);
                    };
                    editor.addEventListener('input', post);
                    editor.addEventListener('keyup', publishFormatState);
                    editor.addEventListener('mouseup', publishFormatState);
                    editor.addEventListener('blur', post);
                    editor.addEventListener('dragover', event => {
                      if (Array.from(event.dataTransfer?.files || []).some(file =>
                          String(file.type || '').startsWith('image/')))
                        event.preventDefault();
                    });
                    editor.addEventListener('drop', event => {
                      const images = Array.from(event.dataTransfer?.files || []).filter(file =>
                        String(file.type || '').startsWith('image/'));
                      if (!images.length) return;
                      event.preventDefault();
                      images.forEach(insertImageFile);
                    });
                    editor.addEventListener('paste', event => {
                      const images = Array.from(event.clipboardData?.items || [])
                        .filter(item => item.kind === 'file' && String(item.type || '').startsWith('image/'))
                        .map(item => item.getAsFile()).filter(Boolean);
                      if (images.length) {
                        event.preventDefault();
                        images.forEach(insertImageFile);
                      } else {
                        setTimeout(post, 0);
                      }
                    });
                    document.addEventListener('contextmenu', event => event.stopPropagation(), true);
                    post();
                    publishFormatState();
                  })();
                </script>
              </body>
              </html>
              """;
    }

    private sealed record EditorState(
        int Revision,
        string? Html,
        string? Text);
}

public sealed record EditorFormatState(string[]? ActiveCommands);
