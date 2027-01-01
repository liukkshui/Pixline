using System.Runtime.InteropServices;
using System.Windows.Threading;
using Sillshot.Diagnostics;

namespace Sillshot.Line;

/// <summary>
/// 晾衣绳按需临时空格键监听：
/// 仅在晾衣绳展开且鼠标正悬停在有效卡片（普通卡片或图集）上时挂载，
/// 离开卡片、收起晾衣绳、或打开预览后立即卸载。
///
/// 安全与隐私铁律：
/// - 绝不注册常驻全局 Space 热键；
/// - 仅检查 vkCode == VK_SPACE（和单次 Ctrl+C），绝不读取、记录或保存任何其他按键；
/// - 存在任何修饰键（Space）、菜单模式、拖动、编辑、截图或冲突状态时原样放行给原前台应用。
/// </summary>
internal sealed class LineSpaceHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint VK_SPACE = 0x20;
    private const uint VK_C = 0x43;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_SHIFT = 0x10;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public int rcCaretLeft, rcCaretTop, rcCaretRight, rcCaretBottom;
    }

    private const uint GUI_INMENUMODE = 0x00000004;
    private const uint GUI_INMOVESIZE = 0x00000002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    private readonly Dispatcher _dispatcher;
    private readonly HookProc _proc;
    private IntPtr _hook;
    private bool _spaceHeld;
    private bool _disposed;

    /// <summary>实时询问当前是否允许在晾衣绳上响应空格预览（快速无阻塞检查）。</summary>
    public Func<bool>? CanInterceptSpace { get; set; }

    /// <summary>允许拦截并触发空格预览时的 UI 线程回调。</summary>
    public Action? SpaceTriggered { get; set; }

    /// <summary>在晾衣绳悬停卡片上按下 Ctrl+C 时的 UI 线程回调。</summary>
    public Action? CopyTriggered { get; set; }

    public bool IsAttached => _hook != IntPtr.Zero;

    public LineSpaceHook()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _proc = OnHook;
    }

    public void SetActive(bool active)
    {
        if (_disposed) return;
        if (active) Attach();
        else Detach();
    }

    private void Attach()
    {
        if (_hook != IntPtr.Zero) return;
        _spaceHeld = false;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, IntPtr.Zero, 0);
        if (_hook == IntPtr.Zero)
            Log.Debug($"晾衣绳临时空格监听挂载失败 Win32={Marshal.GetLastWin32Error()}");
    }

    private void Detach()
    {
        _spaceHeld = false;
        if (_hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    private static bool ShouldLeaveInputToForeground(bool copy = false)
    {
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(0, ref info) || info.hwndActive == IntPtr.Zero ||
            info.hwndCaret != IntPtr.Zero) return true;
        GetWindowThreadProcessId(info.hwndActive, out uint pid);
        if (pid == 0) return true;
        if (pid != (uint)Environment.ProcessId)
        {
            // 外部窗口始终保留复制；有输入焦点时也不抢空格。
            if (copy || (info.hwndFocus != IntPtr.Zero && info.hwndFocus != info.hwndActive))
                return true;
        }
        else if (System.Windows.Input.Keyboard.FocusedElement is
            System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.PasswordBox
            or System.Windows.Controls.ComboBox or System.Windows.Controls.Primitives.ButtonBase)
            return true;
        return (info.flags & (GUI_INMENUMODE | GUI_INMOVESIZE)) != 0 || info.hwndMenuOwner != IntPtr.Zero;
    }

    private IntPtr OnHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
            {
                var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

                // 只看 VK_SPACE 与 Ctrl+C，绝不检查或记录任何其他按键
                if (data.VkCode == VK_SPACE)
                {
                    if (msg is WM_KEYUP or WM_SYSKEYUP)
                    {
                        bool wasHeld = _spaceHeld;
                        _spaceHeld = false;
                        if (wasHeld) return new IntPtr(1);
                    }
                    else if (msg == WM_KEYDOWN)
                    {
                        bool anyModifier = IsDown(VK_CONTROL) || IsDown(VK_MENU) || IsDown(VK_SHIFT) || IsDown(VK_LWIN) || IsDown(VK_RWIN);
                        if (!anyModifier && !ShouldLeaveInputToForeground() && CanInterceptSpace?.Invoke() == true)
                        {
                            if (_spaceHeld) return new IntPtr(1); // 忽略自动重复
                            _spaceHeld = true;
                            var cb = SpaceTriggered;
                            if (cb is not null)
                                _ = _dispatcher.BeginInvoke(DispatcherPriority.Input, cb);
                            return new IntPtr(1);
                        }
                    }
                }
                else if (data.VkCode == VK_C && msg == WM_KEYDOWN)
                {
                    bool onlyCtrl = IsDown(VK_CONTROL) && !IsDown(VK_MENU) && !IsDown(VK_SHIFT) && !IsDown(VK_LWIN) && !IsDown(VK_RWIN);
                    if (onlyCtrl && !ShouldLeaveInputToForeground(copy: true) && CanInterceptSpace?.Invoke() == true)
                    {
                        var cb = CopyTriggered;
                        if (cb is not null)
                        {
                            _ = _dispatcher.BeginInvoke(DispatcherPriority.Input, cb);
                            return new IntPtr(1);
                        }
                    }
                }
            }
        }

        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
    }
}
