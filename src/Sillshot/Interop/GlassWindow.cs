using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Sillshot.Interop;

/// <summary>
/// 窗口材质与圆角（v1.2.7）。
///
/// WPF 没有 backdrop-filter，液态玻璃只能交给 DWM：
///   · Win11 22621+：DwmSetWindowAttribute(SYSTEMBACKDROP_TYPE) → Mica / Acrylic；
///   · Win10 1803+：SetWindowCompositionAttribute(ACCENT_ENABLE_ACRYLICBLURBEHIND)；
///   · 更老系统：返回 false，调用方切不透明近似色（层级与圆角照旧）。
///
/// 前置条件：窗口必须 WindowStyle=None 且 AllowsTransparency=False
/// （允许透明会让 DWM 材质失效，这是最容易踩的一脚）。
/// </summary>
internal static class GlassWindow
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtMainWindow = 2;      // Mica（主窗，整窗取壁纸色调）
    private const int DwmsbtTransientWindow = 3; // Acrylic（浮层）

    private const int WcaAccentPolicy = 19;
    private const int AccentEnableAcrylicBlurBehind = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int State;
        public int Flags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    /// <summary>
    /// 仅启用 Windows 11 原生窗口圆角（不改动背景材质），供 WindowChrome 无边框主窗使用。
    /// </summary>
    public static void ApplyRoundedCorners(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (Environment.OSVersion.Version.Build >= 22000)
        {
            var round = DwmwcpRound;
            DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        }
    }

    /// <summary>
    /// 给窗口套上圆角与玻璃。返回 false 表示这台机器画不出材质，调用方应回退实底色
    /// （圆角仍可能已生效——形状与材质是两件事，返回值只回答材质）。
    /// </summary>
    /// <param name="window">已创建句柄的窗口。</param>
    /// <param name="popover">true = 浮层（Acrylic，更亮更透）；false = 主窗（Mica）。</param>
    public static bool Apply(Window window, bool popover = false)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;

        var build = Environment.OSVersion.Version.Build;
        var cornerOk = false;

        // ① 形状优先。DwmExtendFrameIntoClientArea 在不少构建上会把圆角碾成直角，
        //    所以先立形状、再谈材质。
        if (build >= 22000)
        {
            var round = DwmwcpRound;
            cornerOk = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int)) == 0;
        }

        if (popover)
        {
            // 浮层要把客户区让给 DWM，材质才能透到卡片四周的 Scrim 上。
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            if (build >= 22621)
            {
                var acrylic = DwmsbtTransientWindow;
                if (DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref acrylic, sizeof(int)) == 0) return true;
            }

            if (build >= 17134 && ApplyAcrylic(hwnd, unchecked((int)0xCCFFFFFF))) return true;
            return cornerOk;
        }

        // ② 主窗：不 extend frame。WPF 自己铺玻璃层，客户区保持干净，
        //    这样 DWM 圆角不被摊平；Mica 只负责给窗口外面那圈氛围。
        if (build >= 22621)
        {
            var mica = DwmsbtMainWindow;
            if (DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref mica, sizeof(int)) == 0) return true;
        }

        if (build >= 17134 && ApplyAcrylic(hwnd, unchecked((int)0xB3F2F2F7))) return true;

        return cornerOk;
    }

    private static bool ApplyAcrylic(IntPtr hwnd, int gradientColor)
    {
        var policy = new AccentPolicy
        {
            State = AccentEnableAcrylicBlurBehind,
            Flags = 2,
            GradientColor = gradientColor,
        };

        var size = Marshal.SizeOf<AccentPolicy>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, buffer, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WcaAccentPolicy,
                Data = buffer,
                SizeOfData = size,
            };
            return SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
