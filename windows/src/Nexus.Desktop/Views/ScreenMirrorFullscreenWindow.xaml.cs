using System.Windows;
using Nexus.Desktop.ViewModels;

namespace Nexus.Desktop.Views;

public partial class ScreenMirrorFullscreenWindow : Window
{
    public ScreenMirrorFullscreenWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            Close();
        }
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();
}
