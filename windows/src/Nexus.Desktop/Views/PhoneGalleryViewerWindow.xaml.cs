using System.Windows;
using Nexus.Desktop.ViewModels;

namespace Nexus.Desktop.Views;

public partial class PhoneGalleryViewerWindow : Window
{
    public PhoneGalleryViewerWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private System.Windows.Point _last;
    private void ResetPan(object sender, EventArgs e) => Pan.X = Pan.Y = 0;

    private void StartPan(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.Files.GalleryVideoActive)
        {
            vm.Files.ToggleGalleryVideo();
            return;
        }
        _last = e.GetPosition(this);
        ((UIElement)sender).CaptureMouse();
    }

    private void MovePan(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!((UIElement)sender).IsMouseCaptured || DataContext is not MainViewModel vm) return;
        var position = e.GetPosition(this);
        var half = Math.Max(0, vm.Files.PhoneGalleryViewerZoom - 1) / 2;
        Pan.X = Math.Clamp(Pan.X + position.X - _last.X, -ActualWidth * half, ActualWidth * half);
        Pan.Y = Math.Clamp(Pan.Y + position.Y - _last.Y, -ActualHeight * half, ActualHeight * half);
        _last = position;
    }

    private void EndPan(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        ((UIElement)sender).ReleaseMouseCapture();

    private void TogglePlayback(object sender, RoutedEventArgs e) =>
        (DataContext as MainViewModel)?.ToggleGalleryVideo();

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel) return;
        if (e.Key == System.Windows.Input.Key.Space && viewModel.Files.GalleryVideoActive)
        {
            viewModel.Files.ToggleGalleryVideo();
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.Escape)
        {
            viewModel.PhoneGalleryCloseViewerCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.Left && viewModel.PhoneGalleryPreviousViewerItemCommand.CanExecute(null))
        {
            viewModel.PhoneGalleryPreviousViewerItemCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == System.Windows.Input.Key.Right && viewModel.PhoneGalleryNextViewerItemCommand.CanExecute(null))
        {
            viewModel.PhoneGalleryNextViewerItemCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.OnPhoneGalleryViewerWindowClosed();
        }
    }
}
