using System.Windows;
using UserControl = System.Windows.Controls.UserControl;

namespace Nexus.Desktop.Views;

public partial class WebcamView : UserControl
{
    public WebcamView()
    {
        InitializeComponent();
        IsVisibleChanged += OnWebcamViewVisibleChanged;
    }

    private void OnWebcamViewVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel vm)
        {
            vm.SetWebcamPreviewActive(IsVisible);
        }
    }
}
