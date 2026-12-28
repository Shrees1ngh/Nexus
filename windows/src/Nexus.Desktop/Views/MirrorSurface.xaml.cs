using System.Windows;
using System.Windows.Input;
using Nexus.Desktop.ViewModels;
using Nexus.Runtime.CrossControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace Nexus.Desktop.Views;

public partial class MirrorSurface : System.Windows.Controls.UserControl
{
    private MainViewModel? Model => DataContext as MainViewModel;
    private (double X, double Y, long Tick, string Session)? _press;

    public MirrorSurface()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                ReleasePointer();
                Model?.StopMirrorControl();
            }
        };
    }

    private void ToggleControl(object sender, RoutedEventArgs e) => Model?.ToggleMirrorControl();
    private void GoBack(object sender, RoutedEventArgs e) => Model?.SendMirrorInput(new("right_click"));
    private void GoHome(object sender, RoutedEventArgs e) => Model?.SendMirrorInput(new("middle_click"));

    private (double X, double Y)? Map(MouseEventArgs e)
    {
        if (Model is not { IsMirrorControlled: true, ScreenMirrorPreviewImage: { } frame }) return null;
        var p = e.GetPosition(Preview);
        return MirrorInput.Map(p.X, p.Y, Preview.ActualWidth, Preview.ActualHeight, frame.PixelWidth, frame.PixelHeight);
    }

    private void PointerDown(object sender, MouseButtonEventArgs e)
    {
        if (Map(e) is not { } p || Model?.MirrorControlId is not { } session) return;
        Preview.Focus();
        if (e.ChangedButton == MouseButton.Right)
            e.Handled = Model.SendMirrorInput(new("right_click"));
        else if (e.ChangedButton == MouseButton.Left && Preview.CaptureMouse())
        {
            _press = (p.X, p.Y, Environment.TickCount64, session);
            e.Handled = true;
        }
    }

    private void CancelPointer(object sender, MouseEventArgs e) => _press = null;

    private void ReleasePointer()
    {
        _press = null;
        if (Preview.IsMouseCaptured) Preview.ReleaseMouseCapture();
    }

    private void PointerUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _press is not { } start) return;
        var point = Map(e);
        ReleasePointer();
        if (point is not { } p || Model?.MirrorControlId != start.Session) return;
        var drag = Math.Abs(p.X - start.X) * Preview.ActualWidth > SystemParameters.MinimumHorizontalDragDistance ||
                   Math.Abs(p.Y - start.Y) * Preview.ActualHeight > SystemParameters.MinimumVerticalDragDistance;
        var action = drag ? "drag" : Environment.TickCount64 - start.Tick >= 500 ? "long_press" : "click";
        e.Handled = Model.SendMirrorInput(new(action, p.X, p.Y, start.X, start.Y));
    }

    private void ScrollPhone(object sender, MouseWheelEventArgs e)
    {
        if (Map(e) is not { } p || e.Delta == 0) return;
        e.Handled = Model!.SendMirrorInput(new("scroll", p.X, p.Y, Scroll: Math.Clamp(e.Delta * 3.0, -900, 900)));
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (!Preview.IsKeyboardFocused || Keyboard.Modifiers != ModifierKeys.None) return;
        var action = e.Key switch
        {
            Key.Back => "backspace", Key.Delete => "delete", Key.Enter => "enter", Key.Space => "space", _ => null
        };
        if (action != null) e.Handled = Model?.SendMirrorInput(new(action)) == true;
    }

    private void TypeText(object sender, TextCompositionEventArgs e)
    {
        if (!Preview.IsKeyboardFocused || (Keyboard.Modifiers & ~ModifierKeys.Shift) != 0) return;
        e.Handled = Model?.SendMirrorInput(new("text", Text: e.Text)) == true;
    }
}
