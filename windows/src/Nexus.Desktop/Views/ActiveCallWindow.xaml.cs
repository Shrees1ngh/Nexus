using System.Windows;
using System.Windows.Input;

namespace Nexus.Desktop.Views;

public partial class ActiveCallWindow : Window
{
    public ActiveCallWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => PositionTopRight();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && DeviceToggle.IsChecked == true &&
                Keyboard.FocusedElement is not System.Windows.Controls.ComboBox { IsDropDownOpen: true })
            {
                DeviceToggle.IsChecked = false;
                DeviceToggle.Focus();
                e.Handled = true;
            }
        };
        SizeChanged += (_, _) =>
        {
            if (IsVisible && DeviceToggle.IsChecked == true)
            {
                var area = SystemParameters.WorkArea;
                if (Top >= area.Top && Top < area.Bottom && Top + ActualHeight > area.Bottom)
                    Top = Math.Max(area.Top, area.Bottom - ActualHeight);
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) DeviceToggle.IsChecked = false;
        };
    }

    public void PositionTopRight()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - ActualWidth - 16;
        Top = workArea.Top + 16;
    }

    private void OnDragAreaMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.Button)
        {
            try { DragMove(); } catch { }
        }
    }
}
