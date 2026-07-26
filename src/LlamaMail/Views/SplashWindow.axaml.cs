using Avalonia.Controls;

namespace LlamaMail.Views;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
    }

    public void SetStatus(string status) => StatusText.Text = status;
}
