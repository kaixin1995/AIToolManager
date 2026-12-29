using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AIToolManager.App.ViewModels;

namespace AIToolManager.App.Views;

public partial class ConnectionsView : UserControl
{
    public ConnectionsView()
    {
        InitializeComponent();
    }

    private void OnHeaderSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ConnectionsViewModel vm)
            vm.ResetColumnWidthsCommand.Execute(null);
    }
}
