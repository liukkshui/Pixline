namespace Sillshot.Interop;

using System.Runtime.InteropServices;

/// <summary>
/// 让某个窗口**对截图不可见**（v0.5.6）。
///
/// 解决的问题：长截图用 <c>BitBlt(SRCCOPY | CAPTUREBLT)</c> 抓帧，会把所有顶层浮窗
/// 一起抓进去——包括我们自己的四条红边框和工具条。结果是：
/// - 提示框被截进长图（用户看得到「已拼 N px」的残留）
/// - 红框被截进长图
/// - 更糟的是这些东西**每帧都在变**（像素数字在跳），
///   于是匹配算法把「变化的界面」当成内容位移，拼接彻底失效
///
/// <c>SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)</c> 让窗口在
/// DWM 合成层就被排除在截图之外：BitBlt 看不到它，但用户肉眼能看到。
/// 这正是「自己画的界面不该污染自己的截图」的标准做法。
///
/// Win10 2004（build 19041）起支持 <c>WDA_EXCLUDEFROMCAPTURE</c>；
/// 更早的系统退化成 <c>WDA_MONITOR</c>（截图里显示为黑块，也比留下文字强）。
/// </summary>
public static class WindowCaptureExclusion
{
    /// <summary>窗口在截图里显示为黑块（Win7+）。</summary>
    private const uint WDA_NONE = 0x00000000;

    /// <summary>窗口在截图里显示为黑块（Win7+）。</summary>
    private const uint WDA_MONITOR = 0x00000001;

    /// <summary>窗口完全不出现在截图里（Win10 2004+）。</summary>
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    /// <summary>
    /// 把窗口标记为「截图不可见」。失败时返回 false（调用方据此退到隐藏窗口的兜底方案）。
    /// </summary>
    /// <param name="hwnd">目标窗口句柄。</param>
    public static bool ExcludeFromCapture(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        // 优先用「完全不可见」；老系统不支持时退到「黑块」
        // WDA_MONITOR only substitutes a black rectangle; it is not a clean capture.
        return Environment.OSVersion.Version.Build >= 19041 &&
            SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
    }

    /// <summary>取消排除（恢复成普通窗口）。</summary>
    /// <param name="hwnd">目标窗口句柄。</param>
    public static bool RestoreCapture(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        return SetWindowDisplayAffinity(hwnd, WDA_NONE);
    }
}
