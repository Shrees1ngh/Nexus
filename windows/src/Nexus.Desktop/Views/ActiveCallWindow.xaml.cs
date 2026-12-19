using System.Windows;
using System.Windows.Input;

namespace Nexus.Desktop.Views;

public partial class ActiveCallWindow : Window
{
    public ActiveCallWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => PositionTopRight();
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
