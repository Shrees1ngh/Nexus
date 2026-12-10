using System.Windows;
using Nexus.Desktop.ViewModels;
using MessageBox = System.Windows.MessageBox;
using UserControl = System.Windows.Controls.UserControl;

namespace Nexus.Desktop.Views;

public partial class NotificationsView : UserControl
{
    public NotificationsView()
    {
        InitializeComponent();
    }

    private void OnOpenNotificationSettingsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.SelectedSettingsCategory = SettingsCategory.Notifications;
            vm.SelectedSection = NavSection.Settings;
        }
    }

    private void OnDismissAllClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (!vm.DismissAllNotificationsCommand.CanExecute(null)) return;

        var result = MessageBox.Show(
            "Dismiss all dismissible notifications on your phone?\n\nThis removes them from your Android notification shade. Use \"Clear feed\" to clear only the list on this PC.",
            "Dismiss All Phone Notifications",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            vm.DismissAllNotificationsCommand.Execute(null);
        }
    }
}
