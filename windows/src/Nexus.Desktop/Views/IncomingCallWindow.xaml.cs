using System.Windows;

namespace Nexus.Desktop.Views;

public partial class IncomingCallWindow : Window
{
    public IncomingCallWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => PositionBottomRight();
    }

    public void PositionBottomRight()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - ActualWidth - 16;
        Top = workArea.Bottom - ActualHeight - 16;
    }
}
