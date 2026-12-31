using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Nexus.Desktop.ViewModels;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using UserControl = System.Windows.Controls.UserControl;

namespace Nexus.Desktop.Views;

public partial class FilesView : UserControl
{
    public FilesView()
    {
        InitializeComponent();
    }

    private void OnPhoneGalleryGridHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var oldColumns = vm.PhoneGalleryColumnCount;
        var scrollViewer = FindVisualChild<ScrollViewer>(PhoneGalleryRowsListBox);
        var verticalOffset = scrollViewer?.VerticalOffset ?? 0;
        vm.UpdatePhoneGalleryLayout(e.NewSize.Width);
        if (oldColumns != vm.PhoneGalleryColumnCount)
        {
            Dispatcher.BeginInvoke(
                new Action(() => scrollViewer?.ScrollToVerticalOffset(verticalOffset)),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void OnPhoneGalleryThumbnailClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm &&
            sender is FrameworkElement { DataContext: PhoneGalleryItemView item } &&
            vm.PhoneGalleryOpenViewerCommand.CanExecute(item))
        {
            vm.PhoneGalleryOpenViewerCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnPhoneGalleryThumbnailLoaded(object sender, RoutedEventArgs e)
    {
        RequestPhoneGalleryThumbnail(sender);
    }

    private void OnPhoneGalleryThumbnailDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm && e.OldValue is PhoneGalleryItemView old)
            vm.ReleasePhoneGalleryThumbnail(old);
        RequestPhoneGalleryThumbnail(sender);
    }

    private void OnPhoneGalleryScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.ListBox listBox ||
            DataContext is not MainViewModel vm)
        {
            return;
        }

        var scrollViewer = e.OriginalSource as ScrollViewer ?? FindVisualChild<ScrollViewer>(listBox);
        if (scrollViewer is null ||
            scrollViewer.ViewportHeight <= 0 ||
            scrollViewer.VerticalOffset + scrollViewer.ViewportHeight < scrollViewer.ExtentHeight - 2)
        {
            return;
        }

        if (vm.PhoneGalleryLoadMoreCommand.CanExecute(null))
        {
            vm.PhoneGalleryLoadMoreCommand.Execute(null);
        }
    }

    private void OnPhoneGalleryThumbnailUnloaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm &&
            sender is FrameworkElement { DataContext: PhoneGalleryItemView item })
        {
            vm.ReleasePhoneGalleryThumbnail(item);
        }
    }

    private void RequestPhoneGalleryThumbnail(object sender)
    {
        if (DataContext is MainViewModel vm &&
            sender is FrameworkElement { DataContext: PhoneGalleryItemView item })
        {
            if (((FrameworkElement)sender).IsLoaded)
                vm.PhoneGalleryRequestThumbnailCommand.Execute(item);
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) return match;
            var descendant = FindVisualChild<T>(child);
            if (descendant is not null) return descendant;
        }
        return null;
    }

    private void OnFilesDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnFilesDrop(object sender, DragEventArgs e)
    {
        if (DataContext is MainViewModel vm
            && e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            vm.AddFilesToSend(files);
        }
        e.Handled = true;
    }

    private void OnPhoneStorageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is System.Windows.Controls.ListView lv)
        {
            vm.UpdatePhoneStorageSelection(lv.SelectedItems.OfType<PhoneStorageItemView>());
        }
    }

    private void OnPhoneStorageItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is System.Windows.Controls.ListView lv)
        {
            if (lv.SelectedItem is PhoneStorageItemView item)
            {
                vm.PhoneStorageOpenItemCommand.Execute(item);
            }
        }
    }

    private void OnPhoneStorageKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (vm.PhoneStorageCopySelectedCommand.CanExecute(null))
            {
                vm.PhoneStorageCopySelectedCommand.Execute(null);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Back)
        {
            if (vm.PhoneStorageUpCommand.CanExecute(null))
            {
                vm.PhoneStorageUpCommand.Execute(null);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Enter && sender is System.Windows.Controls.ListView lv && lv.SelectedItem is PhoneStorageItemView item)
        {
            vm.PhoneStorageOpenItemCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnSelectAllPhoneStorageClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.IsPhoneStorageGridView)
            PhoneStorageGridView?.SelectAll();
        else
            PhoneStorageListView?.SelectAll();
    }

    private void OnPhoneStorageListModeChecked(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetPhoneStorageGridView(false);
    }

    private void OnPhoneStorageGridModeChecked(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetPhoneStorageGridView(true);
    }
}
