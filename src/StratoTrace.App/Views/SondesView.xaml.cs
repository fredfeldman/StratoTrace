using System.Windows;
using System.Windows.Controls;
using StratoTrace.App.ViewModels;

namespace StratoTrace.App.Views;

public partial class SondesView : UserControl
{
    public SondesView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is SondesViewModel viewModel && viewModel.Sondes.Count == 0)
        {
            viewModel.RefreshCommand.Execute(null);
        }
    }
}
