using System.Windows;
using Nexus.Desktop.ViewModels;

namespace Nexus.Desktop.Views;

public partial class TroubleshootingWindow : Window
{
    public TroubleshootingWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
