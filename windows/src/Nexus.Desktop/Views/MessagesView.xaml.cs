using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Nexus.Desktop.ViewModels;
using MessageBox = System.Windows.MessageBox;
using TextBox = System.Windows.Controls.TextBox;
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

    private void OnMessageCardMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement card || card.Tag is not string id || DataContext is not MainViewModel vm)
        {
            return;
        }

        // Ignore clicks inside action buttons or text inputs inside the card.
        var current = e.OriginalSource as DependencyObject;
        while (current is not null && !ReferenceEquals(current, card))
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase || current is TextBox)
            {
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }

        e.Handled = true;
        vm.OpenNotificationDetailCommand.Execute(id);
    }

    private void OnReplyInputVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is TextBox tb)
        {
            Dispatcher.BeginInvoke(() =>
            {
                tb.Focus();
                tb.CaretIndex = tb.Text.Length;
            }, DispatcherPriority.Input);
        }
    }

    private void OnReplyInputKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not TextBox tb || tb.Tag is not string id || DataContext is not MainViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            if (vm.SendNotificationReplyCommand.CanExecute(id))
            {
                vm.SendNotificationReplyCommand.Execute(id);
            }
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.CancelNotificationReplyCommand.Execute(id);
        }
    }
}
