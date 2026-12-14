using System.Windows;

namespace Nexus.Desktop.Views;

public partial class WebcamWindow : Window
{
    public WebcamWindow(object dataContext)
    {
        InitializeComponent();
        DataContext = dataContext;
    }
}
