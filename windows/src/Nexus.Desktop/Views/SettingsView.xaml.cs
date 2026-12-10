using System.Windows;
using Nexus.Desktop.ViewModels;
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using UserControl = System.Windows.Controls.UserControl;

namespace Nexus.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private void OnDeviceCardMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu is not null)
        {
            btn.ContextMenu.DataContext = DataContext;
            btn.ContextMenu.PlacementTarget = btn;
            btn.ContextMenu.IsOpen = true;
        }
    }

    private void OnOpenGitHubClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://github.com/Shrees1ngh/Nexus")
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore if default browser cannot be launched.
        }
    }

    private void OnClearClipboardHistoryClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var result = MessageBox.Show(
            "Clear all saved local clipboard history entries?\n\nYour received files, paired devices, certificates, and settings will not be affected.",
            "Clear clipboard history",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (result == MessageBoxResult.Yes)
        {
            vm.ClearClipboardHistoryCommand.Execute(null);
        }
    }

    private void OnClearTransferHistoryClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var result = MessageBox.Show(
            "Clear all completed file transfer history records?\n\nYour received files, paired devices, certificates, and settings will not be affected.",
            "Clear transfer history",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (result == MessageBoxResult.Yes)
        {
            vm.ClearTransferHistoryCommand.Execute(null);
        }
    }
}
