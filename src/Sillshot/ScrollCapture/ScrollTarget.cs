using System.Runtime.InteropServices;
using Sillshot.Interop;

namespace Sillshot.ScrollCapture;

// Bind once, before the overlay appears. Never retarget to the foreground or pointer.
internal sealed class ScrollTarget
{
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static extern bool PostMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    private readonly nint _root;
    private nint _child;
    private readonly uint _pid;
    private uint _thread;
    private readonly NativeMethods.RECT _bounds;
    private NativeMethods.POINT _center;
    private readonly List<NativeMethods.POINT> _probes = new();
    private readonly bool _valid;

    private static nint Root(nint hwnd) => hwnd == 0 ? 0 : NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);

    public ScrollTarget(int left, int top, int width, int height)
    {
        _center = new() { X = left + width/2, Y = top + height/2 };
        _child = NativeMethods.WindowFromPoint(_center);
        _root = Root(_child);
        _thread = GetWindowThreadProcessId(_child, out _pid);
        if (_root == 0 || _thread == 0 || _pid == Environment.ProcessId ||
            _center.X is < short.MinValue or > short.MaxValue ||
            _center.Y is < short.MinValue or > short.MaxValue ||
            !NativeMethods.GetWindowRect(_root, out _bounds)) return;

        // Detect partial occlusion without requiring every selected pixel to belong to one app.
        foreach (int x in new[] { width/8, width/2, width*7/8 })
        foreach (int y in new[] { height/8, height/2, height*7/8 })
        {
            var point = new NativeMethods.POINT { X = left+x, Y = top+y };
            if (Root(NativeMethods.WindowFromPoint(point)) == _root) _probes.Add(point);
        }
        _valid = true;
    }

    public bool OwnsKeyboard => _root != 0 && NativeMethods.GetForegroundWindow() == _root;

    public bool Visible()
    {
        if (!_valid || NativeMethods.WindowFromPoint(_center) != _child || Root(_child) != _root ||
            GetWindowThreadProcessId(_child, out var pid) != _thread || pid != _pid ||
            !NativeMethods.GetWindowRect(_root, out var rect) ||
            rect.Left != _bounds.Left || rect.Top != _bounds.Top ||
            rect.Right != _bounds.Right || rect.Bottom != _bounds.Bottom) return false;
        foreach (var point in _probes)
        {
            var window = Root(NativeMethods.WindowFromPoint(point));
            if (window == _root) continue;
            // On short screens our capture-excluded toolbar can sit over the lower edge.
            GetWindowThreadProcessId(window, out var owner);
            if (owner != Environment.ProcessId) return false;
        }
        return true;
    }

    // Explicitly choose a pane only at the start of a round, never follow the
    // mouse during capture. Keep the same top-level window and process.
    public bool SelectPane(int x, int y)
    {
        if (!_valid || x is < short.MinValue or > short.MaxValue || y is < short.MinValue or > short.MaxValue) return false;
        var point = new NativeMethods.POINT { X = x, Y = y };
        var child = NativeMethods.WindowFromPoint(point);
        if (Root(child) != _root) return false;
        var thread = GetWindowThreadProcessId(child, out var pid);
        if (thread == 0 || pid != _pid) return false;
        _center = point;
        _child = child;
        _thread = thread;
        return true;
    }

    public bool Scroll(int notches, int direction)
    {
        if (direction is not (1 or -1) || notches is < 1 or > 4 || !Visible()) return false;
        // WM_MOUSEWHEEL uses signed screen coordinates, including monitors left of primary.
        const uint wheel = 0x020A;
        int point = unchecked((_center.Y << 16) | (ushort)_center.X);
        uint delta = unchecked((uint)(-direction * NativeMethods.WHEEL_DELTA * notches << 16));
        return PostMessage(_child, wheel, delta, point);
    }
}
