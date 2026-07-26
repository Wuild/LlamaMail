using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using LlamaMail.ViewModels;

namespace LlamaMail.Views;

public partial class SearchOverlayWindow : Window
{
    private MainWindow? _owner;
    private bool _closingFromViewModel;

    public SearchOverlayWindow()
    {
        InitializeComponent();
    }

    public SearchOverlayWindow(MainWindow owner, MainViewModel viewModel)
        : this()
    {
        _owner = owner;
        DataContext = viewModel;
        Opened += OnOpened;
        Closed += OnClosed;
        KeyDown += OnKeyDown;
        _owner.PositionChanged += OwnerBoundsChanged;
        _owner.Resized += OwnerBoundsChanged;
    }

    public void CloseFromViewModel()
    {
        _closingFromViewModel = true;
        Close();
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        SynchronizeBounds();
        Dispatcher.UIThread.Post(() =>
        {
            SearchInput.Focus();
            SearchInput.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OwnerBoundsChanged(object? sender, EventArgs e) => SynchronizeBounds();

    private void SynchronizeBounds()
    {
        if (_owner is null)
            return;

        // Position and FrameSize describe the same outer-window coordinate
        // space. ClientSize plus decoration margins is not equivalent with
        // Avalonia 12's app-drawn chrome and can double-count its overlay.
        var frameSize = _owner.FrameSize ?? _owner.ClientSize;
        Position = _owner.Position;
        Width = frameSize.Width;
        Height = frameSize.Height;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_owner is null)
            return;
        _owner.PositionChanged -= OwnerBoundsChanged;
        _owner.Resized -= OwnerBoundsChanged;
        if (!_closingFromViewModel && DataContext is MainViewModel viewModel)
            viewModel.CloseSearchModalCommand.Execute(null);
    }

    private async void SearchInput_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainViewModel viewModel)
            return;
        e.Handled = true;
        await viewModel.ExecuteMailSearchCommand.ExecuteAsync(null);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || DataContext is not MainViewModel viewModel)
            return;
        e.Handled = true;
        viewModel.CloseSearchModalCommand.Execute(null);
    }

    private void Backdrop_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Backdrop) || DataContext is not MainViewModel viewModel)
            return;
        e.Handled = true;
        viewModel.CloseSearchModalCommand.Execute(null);
    }
}
