using Avalonia.Controls;
using LlamaMail.Services;

namespace LlamaMail.Views;

public partial class AddAccountWindow : Window
{
    public long? AddedAccountId => AccountView.AddedAccountId;

    public AddAccountWindow()
    {
        InitializeComponent();
        AccountView.AccountAdded += (_, _) => Close(true);
        AccountView.CancelRequested += (_, _) => Close(false);
    }

    public AddAccountWindow(AccountService accountService) : this()
    {
        AccountView.Initialize(accountService);
    }
}
