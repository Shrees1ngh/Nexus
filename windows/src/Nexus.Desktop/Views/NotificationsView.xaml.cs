using System.Windows;
using Nexus.Desktop.ViewModels;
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
}
