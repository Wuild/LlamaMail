using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using LlamaMail.Models;
using LlamaMail.Views.Controls;
using Lucide.Avalonia;

namespace LlamaMail.Views;

public sealed class MailFiltersWindow : Window
{
    private readonly AppServices _services;
    private readonly MailAccount _account;
    private readonly ObservableCollection<MailFilter> _filters = [];
    private readonly ListBox _list = new();
    private readonly TextBlock _status = new();
    private readonly StackPanel _emptyState = new();
    private Button? _editButton;
    private Button? _runButton;
    private Button? _deleteButton;

    public MailFiltersWindow(AppServices services, MailAccount account)
    {
        _services = services;
        _account = account;
        Title = $"Message rules — {account.DisplayLabel}";
        Width = 920;
        Height = 680;
        MinWidth = 720;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowDecorations = WindowDecorations.Full;
        Classes.Add("llama-window");
        Content = BuildContent();
        Opened += async (_, _) => await ReloadAsync();
    }

    private Control BuildContent()
    {
        _list.ItemsSource = _filters;
        _list.Classes.Add("rules-list");
        _list.SelectionChanged += (_, _) => UpdateSelectionState();
        _list.ItemTemplate = new FuncDataTemplate<MailFilter>((filter, _) =>
        {
            if (filter is null)
                return new Border();
            var badges = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new Border
                    {
                        Classes =
                        {
                            filter.Enabled
                                ? "rule-badge-enabled"
                                : "rule-badge-disabled"
                        },
                        Child = new TextBlock
                        {
                            Text = filter.Enabled ? "Enabled" : "Disabled",
                            FontSize = 11,
                            FontWeight = FontWeight.SemiBold
                        }
                    },
                    new TextBlock
                    {
                        Text = filter.RunOnIncoming
                            ? "Runs on new mail"
                            : "Manual only",
                        FontSize = 11,
                        Classes = { "muted" },
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            };
            return new Border
            {
                Classes = { "rule-list-card" },
                Child = new StackPanel
                {
                    Spacing = 7,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = filter.Name,
                            FontSize = 15,
                            FontWeight = FontWeight.SemiBold
                        },
                        badges,
                        new TextBlock
                        {
                            Text =
                                $"{filter.Conditions.Count} conditions · " +
                                $"{filter.Actions.Count} actions",
                            FontSize = 11,
                            Classes = { "muted" }
                        }
                    }
                }
            };
        });

        var add = ActionButton("Add rule", Add_Click, primary: true);
        _editButton = ActionButton("Edit", Edit_Click);
        _runButton = ActionButton("Run now", Run_Click);
        _deleteButton = ActionButton("Delete", Delete_Click, danger: true);
        var close = ActionButton("Close", (_, _) => Close());
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _editButton, _runButton, _deleteButton }
        };
        var footerActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { close }
        };
        Grid.SetColumn(footerActions, 1);
        var footer = new Grid
        {
            Classes = { "rule-footer" },
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(24, 12),
            Children = { _status, footerActions }
        };
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.Classes.Add("muted");
        _status.FontSize = 12;

        var title = new StackPanel
        {
            Spacing = 5,
            Children =
            {
                new TextBlock
                {
                    Text = "Message rules",
                    FontSize = 24,
                    FontWeight = FontWeight.SemiBold
                },
                new TextBlock
                {
                    Text =
                        "Apply actions automatically when synchronized messages " +
                        "match sender, recipient, subject, or body conditions.",
                    Classes = { "muted" },
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };
        var headerActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Border
                {
                    Classes = { "rule-account-chip" },
                    Child = new TextBlock
                    {
                        Text = _account.DisplayLabel,
                        FontWeight = FontWeight.SemiBold
                    }
                },
                add
            }
        };
        Grid.SetColumn(headerActions, 1);
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(24, 22, 24, 18),
            Children = { title, headerActions }
        };
        var cardHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(16, 12),
            Children =
            {
                new TextBlock
                {
                    Text = "Your rules",
                    FontSize = 16,
                    FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
        Grid.SetColumn(toolbar, 1);
        cardHeader.Children.Add(toolbar);

        _emptyState.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyState.VerticalAlignment = VerticalAlignment.Center;
        _emptyState.Spacing = 9;
        _emptyState.MaxWidth = 390;
        _emptyState.Children.Add(new Border
        {
            Classes = { "rule-empty-icon" },
            Child = new LucideIcon
            {
                Kind = LucideIconKind.Mail,
                Size = 27,
                StrokeWidth = 1.7,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        });
        _emptyState.Children.Add(new TextBlock
        {
            Text = "No message rules yet",
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        _emptyState.Children.Add(new TextBlock
        {
            Text = "Create a rule to move, mark, or organize messages automatically.",
            Classes = { "muted" },
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        var emptyAdd = ActionButton(
            "Create your first rule", Add_Click, primary: true);
        emptyAdd.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyState.Children.Add(emptyAdd);
        var listHost = new Grid
        {
            Margin = new Thickness(12, 0, 12, 12),
            Children = { _list, _emptyState }
        };
        Grid.SetRow(listHost, 1);
        var contentCard = new Border
        {
            Classes = { "rule-list-surface" },
            Margin = new Thickness(24, 0, 24, 16),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                Children = { cardHeader, listHost }
            }
        };
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children = { header, contentCard, footer }
        };
        Grid.SetRow(contentCard, 1);
        Grid.SetRow(footer, 2);
        UpdateSelectionState();
        return root;
    }

    private static Button ActionButton(
        string label,
        EventHandler<RoutedEventArgs> handler,
        bool primary = false,
        bool danger = false)
    {
        var button = new Button
        {
            Content = label,
            Height = 36,
            Padding = new Thickness(13, 0)
        };
        if (primary)
            button.Classes.Add("primary");
        if (danger)
            button.Classes.Add("danger");
        button.Click += handler;
        return button;
    }

    private void UpdateSelectionState()
    {
        var hasSelection = _list.SelectedItem is MailFilter;
        if (_editButton is not null)
            _editButton.IsEnabled = hasSelection;
        if (_runButton is not null)
            _runButton.IsEnabled = hasSelection;
        if (_deleteButton is not null)
            _deleteButton.IsEnabled = hasSelection;
    }

    private async Task ReloadAsync(long? selectId = null)
    {
        var filters = await _services.BackgroundJobs.RunAsync(
            $"mail-filters-read:{_account.Id}",
            token => _services.Database.GetMailFiltersAsync(
                _account.Id, token));
        _filters.Clear();
        foreach (var filter in filters)
            _filters.Add(filter);
        _list.SelectedItem = selectId is null
            ? _filters.FirstOrDefault()
            : _filters.FirstOrDefault(filter => filter.Id == selectId);
        _emptyState.IsVisible = _filters.Count == 0;
        _list.IsVisible = _filters.Count > 0;
        UpdateSelectionState();
        _status.Text = _filters.Count == 0
            ? "Rules are applied locally as messages synchronize."
            : $"{_filters.Count} rule{(_filters.Count == 1 ? "" : "s")}";
    }

    private async void Add_Click(object? sender, RoutedEventArgs e)
    {
        var editor = new MailFilterEditorWindow(
            _account, await LoadFoldersAsync(), null);
        var request = await editor.ShowDialog<SaveMailFilterRequest?>(this);
        if (request is null)
            return;
        var id = await SaveAsync(request);
        await ReloadAsync(id);
    }

    private async void Edit_Click(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is not MailFilter filter)
            return;
        var editor = new MailFilterEditorWindow(
            _account, await LoadFoldersAsync(), filter);
        var request = await editor.ShowDialog<SaveMailFilterRequest?>(this);
        if (request is null)
            return;
        var id = await SaveAsync(request);
        await ReloadAsync(id);
    }

    private async Task<long> SaveAsync(SaveMailFilterRequest request)
    {
        _status.Text = "Saving rule…";
        return await _services.BackgroundJobs.RunAsync(
            $"mail-filter-save:{_account.Id}",
            token => _services.Database.SaveMailFilterAsync(
                _account.Id, request, token));
    }

    private async void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is not MailFilter filter)
            return;
        await _services.BackgroundJobs.RunAsync(
            $"mail-filter-delete:{_account.Id}",
            token => _services.Database.DeleteMailFilterAsync(
                _account.Id, filter.Id, token));
        await ReloadAsync();
    }

    private async void Run_Click(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is not MailFilter filter)
            return;
        _status.Text = $"Running {filter.Name}…";
        var ids = await _services.BackgroundJobs.RunAsync(
            $"mail-filter-candidates:{_account.Id}",
            token => _services.Database.GetRecentAccountMessageIdsAsync(
                _account.Id, cancellationToken: token));
        var result = await _services.MailFilters.RunAsync(
            _account.Id,
            ids,
            onlyFilterId: filter.Id,
            cancellationToken: default);
        _status.Text =
            $"Checked {result.EvaluatedMessages}; matched " +
            $"{result.MatchedMessages}; applied {result.AppliedActions} actions.";
    }

    private Task<IReadOnlyList<MailFolder>> LoadFoldersAsync() =>
        _services.BackgroundJobs.RunAsync(
            $"mail-filter-folders:{_account.Id}",
            token => _services.Database.GetFoldersAsync(
                _account.Id, token));
}

internal sealed class MailFilterEditorWindow : Window
{
    private readonly MailFilter? _filter;
    private readonly IReadOnlyList<MailFolder> _folders;
    private readonly TextBox _name = new();
    private readonly CheckBox _enabled = new() { Content = "Enabled" };
    private readonly CheckBox _incoming =
        new() { Content = "Run when new mail arrives" };
    private readonly CheckBox _stop =
        new() { Content = "Stop processing later rules" };
    private readonly ComboBox _matchMode = new();
    private readonly StackPanel _conditions = new() { Spacing = 7 };
    private readonly StackPanel _actions = new() { Spacing = 7 };
    private readonly FormToast _validationToast = new();

    public MailFilterEditorWindow(
        MailAccount account,
        IReadOnlyList<MailFolder> folders,
        MailFilter? filter)
    {
        _filter = filter;
        _folders = folders;
        Title = filter is null ? "Create message rule" : "Edit message rule";
        Width = 900;
        Height = 720;
        MinWidth = 740;
        MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowDecorations = WindowDecorations.Full;
        Classes.Add("llama-window");
        Content = BuildContent(account);
        LoadFilter();
    }

    private Control BuildContent(MailAccount account)
    {
        _name.Classes.Add("form-control");
        _name.PlaceholderText = "Rule name";
        _name.MinHeight = 42;
        _matchMode.Classes.Add("form-control");
        _matchMode.MinHeight = 42;
        _matchMode.ItemsSource = new[]
        {
            new FilterOption("all", "Match all conditions"),
            new FilterOption("any", "Match any condition"),
            new FilterOption("all_messages", "Apply to all messages")
        };
        _matchMode.SelectedIndex = 0;

        var addCondition = new Button
        {
            Content = "Add condition",
            Padding = new Thickness(11, 5)
        };
        addCondition.Click += (_, _) => AddCondition();
        var addAction = new Button
        {
            Content = "Add action",
            Padding = new Thickness(11, 5)
        };
        addAction.Click += (_, _) => AddAction();

        var conditionHeader = SectionHeader(
            "Conditions",
            "Choose what a message must match.",
            addCondition);
        var actionHeader = SectionHeader(
            "Actions",
            "Choose what happens to matching messages.",
            addAction);
        var generalCard = new Border
        {
            Classes = { "rule-editor-card" },
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Rule details",
                        FontSize = 16,
                        FontWeight = FontWeight.SemiBold
                    },
                    Field("Name", _name),
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 22,
                        Children = { _enabled, _incoming, _stop }
                    },
                    Field("Messages must", _matchMode)
                }
            }
        };
        var conditionsCard = new Border
        {
            Classes = { "rule-editor-card" },
            Child = new StackPanel
            {
                Spacing = 12,
                Children = { conditionHeader, _conditions }
            }
        };
        var actionsCard = new Border
        {
            Classes = { "rule-editor-card" },
            Child = new StackPanel
            {
                Spacing = 12,
                Children = { actionHeader, _actions }
            }
        };
        var form = new StackPanel
        {
            Margin = new Thickness(24, 0, 24, 24),
            Spacing = 16,
            Children =
            {
                generalCard,
                conditionsCard,
                actionsCard
            }
        };
        var scroller = new ScrollViewer { Content = form };
        var cancel = new Button
        {
            Content = "Cancel",
            Height = 36,
            IsCancel = true
        };
        cancel.Click += (_, _) => Close(null);
        var save = new Button
        {
            Content = _filter is null ? "Create rule" : "Save rule",
            Height = 36,
            IsDefault = true
        };
        save.Classes.Add("primary");
        save.Click += Save_Click;
        var footer = new StackPanel
        {
            Classes = { "rule-footer" },
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(24, 12),
            Children = { cancel, save }
        };
        var pageHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(24, 22, 24, 18),
            Children =
            {
                new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = _filter is null
                                ? "Create a message rule"
                                : "Edit message rule",
                            FontSize = 24,
                            FontWeight = FontWeight.SemiBold
                        },
                        new TextBlock
                        {
                            Text = "Build conditions and actions for incoming mail.",
                            Classes = { "muted" }
                        }
                    }
                }
            }
        };
        var accountChip = new Border
        {
            Classes = { "rule-account-chip" },
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = account.DisplayLabel,
                FontWeight = FontWeight.SemiBold
            }
        };
        Grid.SetColumn(accountChip, 1);
        pageHeader.Children.Add(accountChip);
        Grid.SetRow(scroller, 1);
        Grid.SetRow(footer, 2);
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Children = { pageHeader, scroller, footer, _validationToast }
        };
        Grid.SetRowSpan(_validationToast, 3);
        return root;
    }

    private static StackPanel Field(string label, Control control) =>
        new()
        {
            Spacing = 6,
            Children =
            {
                new TextBlock
                {
                    Text = label,
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold
                },
                control
            }
        };

    private static Grid SectionHeader(
        string text,
        string description,
        Button button)
    {
        Grid.SetColumn(button, 1);
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = text,
                            FontSize = 16,
                            FontWeight = FontWeight.SemiBold
                        },
                        new TextBlock
                        {
                            Text = description,
                            FontSize = 12,
                            Classes = { "muted" }
                        }
                    }
                },
                button
            }
        };
    }

    private void LoadFilter()
    {
        _name.Text = _filter?.Name ?? "";
        _enabled.IsChecked = _filter?.Enabled ?? true;
        _incoming.IsChecked = _filter?.RunOnIncoming ?? true;
        _stop.IsChecked = _filter?.StopProcessing ?? true;
        _matchMode.SelectedItem = _matchMode.ItemsSource!
            .Cast<FilterOption>()
            .FirstOrDefault(option =>
                option.Value == (_filter?.MatchMode ?? "all"));
        foreach (var condition in _filter?.Conditions ?? [])
            AddCondition(condition);
        foreach (var action in _filter?.Actions ?? [])
            AddAction(action);
        if (_conditions.Children.Count == 0)
            AddCondition();
        if (_actions.Children.Count == 0)
            AddAction();
    }

    private void AddCondition(MailFilterCondition? condition = null)
    {
        var field = OptionBox(
            [new("subject", "Subject"), new("from", "From"),
                new("to", "To"), new("body", "Message body")],
            condition?.Field ?? "subject");
        var operation = OptionBox(
            [new("contains", "Contains"), new("not_contains", "Does not contain"),
                new("equals", "Equals"), new("starts_with", "Starts with"),
                new("ends_with", "Ends with")],
            condition?.Operator ?? "contains");
        var value = new TextBox
        {
            Text = condition?.Value ?? "",
            PlaceholderText = "Value"
        };
        value.Classes.Add("form-control");
        value.MinHeight = 40;
        var remove = RemoveButton("Remove condition");
        var rowContent = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("150,180,*,Auto"),
            ColumnSpacing = 9,
            Children = { field, operation, value, remove }
        };
        Grid.SetColumn(operation, 1);
        Grid.SetColumn(value, 2);
        Grid.SetColumn(remove, 3);
        var row = new Border
        {
            Classes = { "rule-builder-row" },
            Tag = new ConditionControls(field, operation, value),
            Child = rowContent
        };
        remove.Click += (_, _) => _conditions.Children.Remove(row);
        _conditions.Children.Add(row);
    }

    private void AddAction(MailFilterAction? action = null)
    {
        var type = OptionBox(
            [new("move_to_folder", "Move to folder"),
                new("mark_read", "Mark as read"),
                new("mark_unread", "Mark as unread")],
            action?.Type ?? "move_to_folder");
        var folder = OptionBox(
            _folders.Select(item =>
                new FilterOption(item.Path, item.DisplayName)).ToArray(),
            action?.Value ?? _folders.FirstOrDefault()?.Path ?? "");
        var remove = RemoveButton("Remove action");
        var rowContent = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("210,*,Auto"),
            ColumnSpacing = 9,
            Children = { type, folder, remove }
        };
        Grid.SetColumn(folder, 1);
        Grid.SetColumn(remove, 2);
        var row = new Border
        {
            Classes = { "rule-builder-row" },
            Tag = new ActionControls(type, folder),
            Child = rowContent
        };
        void UpdateFolderVisibility() =>
            folder.IsVisible =
                (type.SelectedItem as FilterOption)?.Value == "move_to_folder";
        type.SelectionChanged += (_, _) => UpdateFolderVisibility();
        UpdateFolderVisibility();
        remove.Click += (_, _) => _actions.Children.Remove(row);
        _actions.Children.Add(row);
    }

    private static Button RemoveButton(string tooltip)
    {
        var button = new Button
        {
            Classes = { "rule-remove" },
            Width = 40,
            Height = 40,
            Padding = new Thickness(0),
            Content = new LucideIcon
            {
                Kind = LucideIconKind.Trash2,
                Size = 16,
                StrokeWidth = 1.8
            }
        };
        ToolTip.SetTip(button, tooltip);
        return button;
    }

    private static ComboBox OptionBox(
        IReadOnlyList<FilterOption> options,
        string selectedValue)
    {
        var box = new ComboBox
        {
            ItemsSource = options,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 40,
            Classes = { "form-control" }
        };
        box.SelectedItem = options.FirstOrDefault(option =>
            option.Value.Equals(
                selectedValue,
                StringComparison.OrdinalIgnoreCase)) ??
            options.FirstOrDefault();
        return box;
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        var mode = (_matchMode.SelectedItem as FilterOption)?.Value ?? "all";
        var conditions = _conditions.Children
            .OfType<Border>()
            .Select(row => row.Tag)
            .OfType<ConditionControls>()
            .Select(row => new MailFilterCondition(
                0,
                (row.Field.SelectedItem as FilterOption)?.Value ?? "subject",
                (row.Operator.SelectedItem as FilterOption)?.Value ?? "contains",
                row.Value.Text?.Trim() ?? ""))
            .Where(condition => condition.Value.Length > 0)
            .ToArray();
        var actions = _actions.Children
            .OfType<Border>()
            .Select(row => row.Tag)
            .OfType<ActionControls>()
            .Select(row =>
            {
                var type = (row.Type.SelectedItem as FilterOption)?.Value ??
                           "mark_read";
                return new MailFilterAction(
                    0,
                    type,
                    type == "move_to_folder"
                        ? (row.Folder.SelectedItem as FilterOption)?.Value ?? ""
                        : "");
            })
            .Where(action =>
                action.Type != "move_to_folder" || action.Value.Length > 0)
            .ToArray();
        if (string.IsNullOrWhiteSpace(_name.Text))
        {
            _validationToast.ShowFor("Enter a rule name.", _name);
            return;
        }
        if (mode != "all_messages" && conditions.Length == 0)
        {
            _validationToast.Show("Add at least one complete condition.");
            return;
        }
        if (actions.Length == 0)
        {
            _validationToast.Show("Add at least one complete action.");
            return;
        }
        Close(new SaveMailFilterRequest(
            _filter?.Id,
            _name.Text.Trim(),
            _enabled.IsChecked == true,
            _incoming.IsChecked == true,
            mode,
            _stop.IsChecked == true,
            conditions,
            actions));
    }

    private sealed record FilterOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record ConditionControls(
        ComboBox Field,
        ComboBox Operator,
        TextBox Value);

    private sealed record ActionControls(
        ComboBox Type,
        ComboBox Folder);
}
