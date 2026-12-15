using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Nexus.Desktop.ViewModels;
using UserControl = System.Windows.Controls.UserControl;

namespace Nexus.Desktop.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
    }

    private void OnHomeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 860;
        if (compact)
        {
            Grid.SetColumn(SecondaryColumn, 0);
            Grid.SetRow(SecondaryColumn, 1);
            SecondaryColumn.Margin = new Thickness(0, 14, 0, 0);
            DashboardGrid.ColumnDefinitions[1].Width = new GridLength(0);
            DashboardGrid.ColumnDefinitions[2].Width = new GridLength(0);
            QuickActionsGrid.Columns = e.NewSize.Width < 520 ? 2 : 4;
        }
        else
        {
            Grid.SetColumn(SecondaryColumn, 2);
            Grid.SetRow(SecondaryColumn, 0);
            SecondaryColumn.Margin = new Thickness(0);
            DashboardGrid.ColumnDefinitions[1].Width = new GridLength(18);
            DashboardGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            QuickActionsGrid.Columns = 4;
        }
    }

    private void OnDeviceOverflowClick(object sender, RoutedEventArgs e)
    {
        if (DeviceMenuButton.ContextMenu is not null)
        {
            DeviceMenuButton.ContextMenu.PlacementTarget = DeviceMenuButton;
            DeviceMenuButton.ContextMenu.IsOpen = true;
        }
    }

    private void OnMediaSessionPickerClick(object sender, RoutedEventArgs e)
    {
        if (MediaSessionPickerBtn.ContextMenu is not null)
        {
            MediaSessionPickerBtn.ContextMenu.PlacementTarget = MediaSessionPickerBtn;
            MediaSessionPickerBtn.ContextMenu.IsOpen = true;
        }
    }

    private void OnVolumeSliderDragStarted(object sender, DragStartedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetVolumeDragging(true);
    }

    private void OnVolumeSliderDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetVolumeDragging(false);
    }

    private void OnBrightnessSliderDragStarted(object sender, DragStartedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetBrightnessDragging(true);
    }

    private void OnBrightnessSliderDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetBrightnessDragging(false);
    }

    private void OnVolumeGaugeDragStarted(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetVolumeDragging(true);
    }

    private void OnVolumeGaugeDragCompleted(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetVolumeDragging(false);
    }

    private void OnBrightnessGaugeDragStarted(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetBrightnessDragging(true);
    }

    private void OnBrightnessGaugeDragCompleted(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm) vm.SetBrightnessDragging(false);
    }
}
