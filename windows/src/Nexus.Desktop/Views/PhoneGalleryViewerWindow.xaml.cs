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

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel) return;
        if (e.Key == System.Windows.Input.Key.Escape)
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
