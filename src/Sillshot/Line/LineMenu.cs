using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Sillshot.Interop;

namespace Sillshot.Line;

// Shelf windows intentionally do not activate. WPF capture alone may miss
// clicks in another process, especially when the shelf would otherwise retract.
internal static class LineMenu
{
    private static ContextMenu? _current;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    public static bool IsAnyOpen => _current is { IsOpen: true };

    public static bool IsOpenFor(Window window) =>
        _current is { IsOpen: true, PlacementTarget: { } owner } && Window.GetWindow(owner) == window;

    public static void CloseFor(Window window)
    {
        if (IsOpenFor(window)) _current!.IsOpen = false;
    }

    public static void Show(FrameworkElement owner, ContextMenu menu)
    {
        if (_current != null) _current.IsOpen = false;
        menu.PlacementTarget = owner;
        menu.StaysOpen = false;
        _current = menu;

        var watch = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };
        bool down = ButtonDown();
        void Close() => menu.IsOpen = false;
        void OwnerHidden(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!owner.IsVisible) Close();
        }
        void Unload(object sender, RoutedEventArgs e) => Close();
        void Cleanup(object? sender, RoutedEventArgs e)
        {
            watch.Stop();
            owner.IsVisibleChanged -= OwnerHidden;
            owner.Unloaded -= Unload;
            if (ReferenceEquals(_current,menu)) _current = null;
        }

        owner.IsVisibleChanged += OwnerHidden;
        owner.Unloaded += Unload;
        menu.Closed += Cleanup;
        menu.PreviewMouseDown += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source ||
                ItemsControl.ContainerFromElement(menu,source) is not MenuItem)
                Close();
        };
        watch.Tick += (_, _) =>
        {
            if (!menu.IsOpen) { Cleanup(null, new RoutedEventArgs()); return; }
            if (GetAsyncKeyState(0x1B) < 0) { Close(); return; }
            bool pressed = ButtonDown();
            if (pressed && !down && menu.IsVisible && NativeMethods.CursorPhysical() is Point cursor &&
                !new Rect(menu.RenderSize).Contains(menu.PointFromScreen(cursor)))
                Close();
            down = pressed;
        };
        try
        {
            menu.IsOpen = true;
            if (menu.IsOpen) watch.Start();
            else Cleanup(null,new RoutedEventArgs());
        }
        catch
        {
            Cleanup(null,new RoutedEventArgs());
            throw;
        }
    }

    private static bool ButtonDown() =>
        GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 || GetAsyncKeyState(4) < 0;
}
