using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LlamaMail.Models;
using Lucide.Avalonia;

namespace LlamaMail.Views.Controls;

public partial class RecipientInput : UserControl
{
    private static readonly Regex AddressRegex = new(
        """^[A-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Z0-9](?:[A-Z0-9-]{0,61}[A-Z0-9])?(?:\.[A-Z0-9](?:[A-Z0-9-]{0,61}[A-Z0-9])?)+$""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly TextBox _input = new()
    {
        MinWidth = 190,
        MinHeight = 30,
        Padding = new Avalonia.Thickness(5, 0),
        Background = Brushes.Transparent,
        BorderThickness = new Avalonia.Thickness(0),
        VerticalContentAlignment = VerticalAlignment.Center
    };
    private IReadOnlyList<RecipientSuggestion> _suggestions = [];
    private bool _suggestionPickPending;
    private bool _suppressSuggestionFiltering;
    private bool _retainSuggestionPopup;
    private int _keyboardSuggestionIndex = -1;

    public RecipientInput()
    {
        InitializeComponent();
        SuggestionList.ItemsSource = FilteredSuggestions;
        SuggestionList.IsVisible = false;
        _input.Classes.Add("recipient-draft");
        _input.TextChanged += Input_TextChanged;
        _input.KeyDown += Input_KeyDown;
        _input.GotFocus += Input_GotFocus;
        _input.LostFocus += Input_LostFocus;
        RenderTokens();
    }

    public ObservableCollection<string> Recipients { get; } = [];
    public ObservableCollection<RecipientSuggestion> FilteredSuggestions { get; } = [];
    public event EventHandler? DraftTextChanged;

    private string _placeholder = "";

    public string Placeholder
    {
        get => _placeholder;
        set
        {
            _placeholder = value;
            _input.PlaceholderText = Recipients.Count == 0 ? value : "";
        }
    }

    public string Value => string.Join("; ", Recipients);
    public string DraftValue => string.Join(
        "; ",
        Recipients
            .Append(_input.Text?.Trim() ?? "")
            .Where(value => value.Length > 0));

    public void DismissSuggestions()
    {
        SuggestionPopup.IsOpen = false;
        _keyboardSuggestionIndex = -1;
    }

    public void ConnectRightAddon()
    {
        InputBorder.CornerRadius = new Avalonia.CornerRadius(6, 0, 0, 6);
        InputBorder.BorderThickness = new Avalonia.Thickness(1, 1, 0, 1);
    }

    public void SetSuggestions(IEnumerable<RecipientSuggestion> suggestions)
    {
        SuggestionPopup.IsOpen = false;
        _suggestions = suggestions
            .DistinctBy(item => item.Email, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        FilterSuggestions();
    }

    public void SetRecipients(string? value)
    {
        Recipients.Clear();
        foreach (var address in SplitAddresses(value))
            AddRecipient(address);
        RenderTokens();
    }

    public bool CommitPending()
    {
        var draft = _input.Text?.Trim() ?? "";
        if (draft.Length == 0)
            return true;
        var chunks = draft.Split(
            [',', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var addresses = chunks.Select(NormalizeAddress).ToArray();
        if (addresses.Length == 0 || addresses.Any(address => address is null))
            return false;
        foreach (var address in addresses.OfType<string>())
            AddRecipient(address);
        _input.Text = "";
        RenderTokens();
        FilterSuggestions();
        return true;
    }

    private bool AddRecipient(string raw)
    {
        var address = NormalizeAddress(raw);
        if (address is null)
            return false;
        if (Recipients.Any(item => item.Equals(address, StringComparison.OrdinalIgnoreCase)))
            return true;
        Recipients.Add(address);
        return true;
    }

    private void RemoveRecipient(string address)
    {
        var item = Recipients.FirstOrDefault(
            value => value.Equals(address, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
            Recipients.Remove(item);
        RenderTokens();
        FilterSuggestions();
        _input.Focus();
    }

    private void RenderTokens()
    {
        for (var index = TokenPanel.Children.Count - 1; index >= 0; index--)
        {
            if (!ReferenceEquals(TokenPanel.Children[index], _input))
                TokenPanel.Children.RemoveAt(index);
        }

        var insertIndex = 0;
        foreach (var recipient in Recipients)
        {
            var remove = new Button
            {
                DataContext = recipient,
                Width = 18,
                Height = 18,
                Padding = new Avalonia.Thickness(0),
                Content = new LucideIcon
                {
                    Kind = LucideIconKind.X,
                    Size = 10,
                    StrokeWidth = 2
                }
            };
            remove.Classes.Add("recipient-chip-remove");
            remove.Click += (_, _) => RemoveRecipient(recipient);

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = recipient,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        MaxWidth = 260,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    remove
                }
            };
            var chip = new Border
            {
                Child = content,
                Margin = new Avalonia.Thickness(0, 2, 5, 2)
            };
            chip.Classes.Add("recipient-chip");
            TokenPanel.Children.Insert(insertIndex++, chip);
        }
        _input.PlaceholderText = Recipients.Count == 0 ? Placeholder : "";
        if (!TokenPanel.Children.Contains(_input))
            TokenPanel.Children.Add(_input);
    }

    private void Input_TextChanged(object? sender, TextChangedEventArgs e)
    {
        DraftTextChanged?.Invoke(this, EventArgs.Empty);
        if (_suppressSuggestionFiltering)
            return;

        var text = _input.Text ?? "";
        if (text.EndsWith(',') || text.EndsWith(';'))
            CommitPending();
        else
            FilterSuggestions();
    }

    private void Input_GotFocus(object? sender, RoutedEventArgs e)
    {
        if (!_suppressSuggestionFiltering)
            FilterSuggestions();
    }

    private void Input_LostFocus(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!_retainSuggestionPopup &&
                    !_input.IsFocused &&
                    !SuggestionPopup.IsPointerOver)
                {
                    CommitPending();
                    SuggestionPopup.IsOpen = false;
                }
            },
            DispatcherPriority.Background);
    }

    private void Input_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && FilteredSuggestions.Count > 0)
        {
            _keyboardSuggestionIndex = Math.Min(
                _keyboardSuggestionIndex + 1,
                FilteredSuggestions.Count - 1);
            SuggestionPopup.IsOpen = true;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up && FilteredSuggestions.Count > 0)
        {
            _keyboardSuggestionIndex = Math.Max(0, _keyboardSuggestionIndex - 1);
            e.Handled = true;
            return;
        }
        if (e.Key is Key.Enter or Key.Tab)
        {
            if (_keyboardSuggestionIndex >= 0 &&
                _keyboardSuggestionIndex < FilteredSuggestions.Count)
                PickSuggestion(FilteredSuggestions[_keyboardSuggestionIndex]);
            else
                CommitPending();
            e.Handled = e.Key == Key.Enter;
            return;
        }
        if (e.Key == Key.Escape)
        {
            SuggestionPopup.IsOpen = false;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Back &&
            string.IsNullOrEmpty(_input.Text) &&
            Recipients.Count > 0)
        {
            RemoveRecipient(Recipients[^1]);
            e.Handled = true;
        }
    }

    private void SuggestionButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RecipientSuggestion suggestion })
            PickSuggestion(suggestion);
    }

    private void InputBorder_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _input.Focus();
        FilterSuggestions();
    }

    private void PickSuggestion(RecipientSuggestion suggestion)
    {
        if (_suggestionPickPending)
            return;

        _suggestionPickPending = true;
        _retainSuggestionPopup = true;
        try
        {
            // Apply the recipient during the button press, before the native
            // popup can process focus loss. Refreshing the popup's own items
            // remains deferred until this routed event has completed.
            _suppressSuggestionFiltering = true;
            AddRecipient(suggestion.Email);
            _input.Text = "";
            RenderTokens();
            _keyboardSuggestionIndex = -1;
        }
        finally
        {
            _suppressSuggestionFiltering = false;
            _suggestionPickPending = false;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                _input.Focus();
                FilterSuggestions();
                _retainSuggestionPopup = false;
            },
            DispatcherPriority.Background);
    }

    private void FilterSuggestions()
    {
        var query = (_input.Text ?? "").Trim();
        var existing = Recipients.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = _suggestions
            .Where(item => !existing.Contains(item.Email))
            .Where(item =>
                query.Length == 0 ||
                item.Email.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.DisplayLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(10)
            .ToArray();
        FilteredSuggestions.Clear();
        foreach (var suggestion in matches)
            FilteredSuggestions.Add(suggestion);
        _keyboardSuggestionIndex = -1;
        var hasMatches = FilteredSuggestions.Count > 0;
        SuggestionList.IsVisible = hasMatches;
        SuggestionPopup.IsOpen =
            hasMatches &&
            (_input.IsFocused || _retainSuggestionPopup);
    }

    private static IEnumerable<string> SplitAddresses(string? value) =>
        (value ?? "").Split(
            [',', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string? NormalizeAddress(string raw)
    {
        var value = raw.Trim().Trim('"');
        var openingBracket = value.LastIndexOf('<');
        var closingBracket = value.LastIndexOf('>');
        if (openingBracket >= 0 && closingBracket > openingBracket)
            value = value[(openingBracket + 1)..closingBracket].Trim();
        value = value.ToLowerInvariant();
        return AddressRegex.IsMatch(value) ? value : null;
    }
}
