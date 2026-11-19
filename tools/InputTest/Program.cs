// 输入注入自测工具：用 SendInput 驱动 Sillshot 完整跑一遍长截图流程。
//
// 目的：不靠人手，自己验证「滚动中追帧」是否真的能拼上。
// 做法：打开一个已知可滚动的目标 -> 触发长截图热键 -> 拖框 -> 用滚轮滚动 -> 观察结果。
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

internal static class InputTest
{
    // ---------- Win32 ----------
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    // ---------- 基础动作 ----------

    private static void Key(ushort vk, bool up)
    {
        var inp = new INPUT[1];
        inp[0].type = INPUT_KEYBOARD;
        inp[0].u.ki.wVk = vk;
        inp[0].u.ki.dwFlags = up ? KEYEVENTF_KEYUP : 0;
        SendInput(1, inp, Marshal.SizeOf<INPUT>());
    }

    private static void Tap(ushort vk, int holdMs = 40)
    {
        Key(vk, false);
        Thread.Sleep(holdMs);
        Key(vk, true);
        Thread.Sleep(30);
    }

    private static void MouseAbs(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(20);
    }

    private static void LeftDown() { var i = new INPUT[1]; i[0].type = INPUT_MOUSE; i[0].u.mi.dwFlags = MOUSEEVENTF_LEFTDOWN; SendInput(1, i, Marshal.SizeOf<INPUT>()); }
    private static void LeftUp() { var i = new INPUT[1]; i[0].type = INPUT_MOUSE; i[0].u.mi.dwFlags = MOUSEEVENTF_LEFTUP; SendInput(1, i, Marshal.SizeOf<INPUT>()); }

    private static void Wheel(int notches)
    {
        var inp = new INPUT[1];
        inp[0].type = INPUT_MOUSE;
        inp[0].u.mi.dwFlags = MOUSEEVENTF_WHEEL;
        inp[0].u.mi.mouseData = unchecked((uint)(-120 * notches));   // 负 = 向下滚
        SendInput(1, inp, Marshal.SizeOf<INPUT>());
    }

    private static void Drag(int x1, int y1, int x2, int y2, int steps = 12)
    {
        MouseAbs(x1, y1);
        Thread.Sleep(120);
        LeftDown();
        Thread.Sleep(120);
        for (var i = 1; i <= steps; i++)
        {
            var x = x1 + (x2 - x1) * i / steps;
            var y = y1 + (y2 - y1) * i / steps;
            SetCursorPos(x, y);
            Thread.Sleep(25);
        }
        Thread.Sleep(150);
        LeftUp();
        Thread.Sleep(300);
    }

    // ---------- 主流程 ----------

    private static void Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0] : "help";

        Console.WriteLine($"屏幕: {GetSystemMetrics(SM_CXSCREEN)}x{GetSystemMetrics(SM_CYSCREEN)}");

        switch (mode)
        {
            case "hotkey":
            {
                // 触发长截图热键 Alt+C
                var vkMenu = (ushort)0x12;   // Alt
                var vkC = (ushort)0x43;      // C
                Key(vkMenu, false);
                Thread.Sleep(80);
                Tap(vkC, 40);
                Key(vkMenu, true);
                Console.WriteLine("已发送 Alt+C");
                break;
            }

            case "select":
            {
                // 在已打开的长截图覆盖层上拖框
                var x1 = int.Parse(args[1]);
                var y1 = int.Parse(args[2]);
                var x2 = int.Parse(args[3]);
                var y2 = int.Parse(args[4]);
                Drag(x1, y1, x2, y2);
                Console.WriteLine($"已拖框 ({x1},{y1}) -> ({x2},{y2})");
                break;
            }

            case "scroll":
            {
                // 在指定点滚动。args: x y rounds notchesPerRound delayMs
                var x = int.Parse(args[1]);
                var y = int.Parse(args[2]);
                var rounds = int.Parse(args[3]);
                var notches = args.Length > 4 ? int.Parse(args[4]) : 3;
                var delay = args.Length > 5 ? int.Parse(args[5]) : 400;

                MouseAbs(x, y);
                Thread.Sleep(200);
                for (var r = 0; r < rounds; r++)
                {
                    Wheel(notches);
                    Console.WriteLine($"  轮 {r + 1}/{rounds}: 滚 {notches} 格");
                    Thread.Sleep(delay);
                }
                break;
            }

            case "key":
            {
                // 发送单个键：args vkCode
                var vk = ushort.Parse(args[1]);
                Tap(vk, 50);
                Console.WriteLine($"已发送 VK=0x{vk:X2}");
                break;
            }

            case "fg":
            {
                // 把指定 PID 的窗口拉到前台
                var pid = int.Parse(args[1]);
                try
                {
                    var p = Process.GetProcessById(pid);
                    SetForegroundWindow(p.MainWindowHandle);
                    Console.WriteLine($"已前置 PID={pid} hwnd={p.MainWindowHandle}");
                }
                catch (Exception ex) { Console.WriteLine("失败: " + ex.Message); }
                break;
            }

            default:
                Console.WriteLine("用法: InputTest hotkey | select x1 y1 x2 y2 | scroll x y rounds [notches] [delayMs] | key vk | fg pid");
                break;
        }
    }
}
