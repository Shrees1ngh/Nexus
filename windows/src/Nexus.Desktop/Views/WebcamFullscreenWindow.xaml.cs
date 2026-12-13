using System.Windows;
using System.Windows.Input;

namespace Nexus.Desktop.Views;

public partial class WebcamFullscreenWindow : Window
{
    public WebcamFullscreenWindow(object dataContext)
    {
        InitializeComponent();
        DataContext = dataContext;
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }
}
