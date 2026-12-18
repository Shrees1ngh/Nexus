using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
