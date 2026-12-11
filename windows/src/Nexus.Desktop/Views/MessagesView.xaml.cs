using System.Windows;
using Nexus.Desktop.ViewModels;
using MessageBox = System.Windows.MessageBox;
using UserControl = System.Windows.Controls.UserControl;

namespace Nexus.Desktop.Views;

public partial class MessagesView : UserControl
{
    public MessagesView()
    {
        InitializeComponent();
    }

    private void OnMessageTreeSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is MainViewModel vm && e.NewValue is MessageTreeNodeView node)
        {
            vm.SelectMessageTreeNodeCommand.Execute(node.NodeId);
        }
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
            "Dismiss all clearable items on your phone?\n\nUse \"Clear\" to remove items only from this PC.",
            "Dismiss All",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            vm.DismissAllNotificationsCommand.Execute(null);
        }
    }
}
