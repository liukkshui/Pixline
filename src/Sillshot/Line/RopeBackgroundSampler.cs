using System.Runtime.InteropServices;
using Microsoft.Win32;
using Sillshot.Core;
using Sillshot.Diagnostics;
using Sillshot.Interop;

namespace Sillshot.Line;

/// <summary>
/// 极低开销的绳带背景采样器（零每帧 GDI 对象分配、零 BitmapSource 分配、零 byte[] 分配）。
/// 关键机制：
/// 1. 复用内存 DC 与 32bpp top-down DIBSection，仅在采样条带尺寸变化时重建；
/// 2. 使用 BitBlt(SRCCOPY) 且刻意不带 CAPTUREBLT：Windows DWM 自动跳过所有 WS_EX_LAYERED 分层窗口
///    （含 Pixline 自身绳索、夹子、卡片、便笺、虚影与预览窗），无需隐藏窗口（0 闪烁），
///    亦无需修改 WindowDisplayAffinity（完整保留远控/录屏可见性）；
/// 3. 完整支持混合 DPI、负坐标显示器与上下排列显示器。
/// </summary>
internal sealed class RopeBackgroundSampler : IDisposable
{
    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _oldObj;
    private IntPtr _dibBits;
    private int _dibWidth;
    private int _dibHeight;
    private byte[] _pixelBuffer = Array.Empty<byte>();
    private bool _disposed;

    // 缓存系统浅/深色主题查询，避免采样失败回退时频繁读注册表。
    private static long _lastThemeCheckTick;
    private static bool _cachedSystemDark;

    /// <summary>
    /// 计算当前显示器上绳索附近的物理像素采样条带矩形（严格限制在该显示器物理边界内）。
    /// </summary>
    public static PixelRect ComputeStripRect(ScreenGeometry geometry, double ropeBaseYDip)
    {
        var scale = geometry.Scale > 0 ? geometry.Scale : 1.0;
        var bounds = geometry.PhysicalBounds;

        // 水平左右各内缩 4% 避开最边缘停靠栏/滚动条。
        // Four actual scanlines for the four rows consumed by AnalyzeStrip.
        // Stay above the rope and cards; preserve the full horizontal gradient domain.
        var height = Math.Min(4, bounds.Height);
        var bottom = bounds.Top + (int)Math.Round((ropeBaseYDip - 4) * scale);
        var y = Math.Clamp(bottom - height, bounds.Top, bounds.Bottom - height);
        return new PixelRect(bounds.Left, y, bounds.Width, height);
    }

    /// <summary>
    /// 抓取指定显示器的绳带背景并完成 32 段稀疏感知亮度与局部对比度统计。
    /// 返回 false 表示本次抓屏失败（如锁屏、UAC、远程会话断开等），调用方应保留上次有效颜色。
    /// </summary>
    public bool TrySampleStrip(
        ScreenGeometry geometry,
        double ropeBaseYDip,
        out RopeSampleFrame frame,
        ReadOnlySpan<(int StartX, int EndX)> excludedXRanges = default)
    {
        frame = default!;
        if (_disposed || geometry.Width <= 0 || geometry.Height <= 0) return false;

        var rect = ComputeStripRect(geometry, ropeBaseYDip);
        if (rect.Width <= 0 || rect.Height <= 0) return false;

        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;

        try
        {
            if (!EnsureDib(screenDc, rect.Width, rect.Height)) return false;

            // 关键：仅传 SRCCOPY（不传 CAPTUREBLT），自动跳过所有 WS_EX_LAYERED 分层窗口，
            // 直接读取绳索和卡片下方的真实桌面/应用画面，0 闪烁且不影响远控与录屏。
            if (!NativeMethods.BitBlt(
                    _memDc, 0, 0, rect.Width, rect.Height,
                    screenDc, rect.Left, rect.Top,
                    NativeMethods.SRCCOPY))
            {
                return false;
            }

            NativeMethods.GdiFlush();

            // A smaller monitor may reuse a wider DIB. Its rows retain the allocated pitch.
            var stride = _dibWidth * 4;
            var byteCount = stride * rect.Height;
            if (_pixelBuffer.Length < byteCount)
            {
                _pixelBuffer = new byte[byteCount];
            }

            Marshal.Copy(_dibBits, _pixelBuffer, 0, byteCount);
            frame = RopeColorEngine.AnalyzeStrip(
                _pixelBuffer.AsSpan(0, byteCount),
                stride,
                rect.Width,
                rect.Height,
                RopeColorEngine.DefaultSampleSegments,
                excludedXRanges);
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"绳带背景采样异常，保留上次配色：{ex.Message}");
            return false;
        }
        finally
        {
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>查询 Windows 当前应用/系统是否为深色主题，作为采样首次失败时的安全回退。</summary>
    public static bool IsSystemDarkTheme()
    {
        var now = Environment.TickCount64;
        if (now - _lastThemeCheckTick < 5000 && _lastThemeCheckTick != 0)
            return _cachedSystemDark;

        _lastThemeCheckTick = now;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int lightVal)
            {
                _cachedSystemDark = lightVal == 0;
                return _cachedSystemDark;
            }
            if (key?.GetValue("SystemUsesLightTheme") is int sysLightVal)
            {
                _cachedSystemDark = sysLightVal == 0;
                return _cachedSystemDark;
            }
        }
        catch
        {
            // 忽略注册表读取异常，沿用上次缓存。
        }
        return _cachedSystemDark;
    }

    private bool EnsureDib(IntPtr screenDc, int width, int height)
    {
        if (_memDc != IntPtr.Zero && _dib != IntPtr.Zero && _dibBits != IntPtr.Zero &&
            _dibWidth >= width && _dibHeight >= height)
        {
            return true;
        }

        ReleaseGdiResources();

        var memDc = NativeMethods.CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero) return false;

        var bmi = new NativeMethods.BITMAPINFO
        {
            bmiHeader = new NativeMethods.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down，行序与托管数组一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeMethods.BI_RGB,
            }
        };

        var dib = NativeMethods.CreateDIBSection(
            screenDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero || bits == IntPtr.Zero)
        {
            NativeMethods.DeleteDC(memDc);
            return false;
        }

        var oldObj = NativeMethods.SelectObject(memDc, dib);
        if (oldObj == IntPtr.Zero)
        {
            NativeMethods.DeleteObject(dib);
            NativeMethods.DeleteDC(memDc);
            return false;
        }

        _memDc = memDc;
        _dib = dib;
        _oldObj = oldObj;
        _dibBits = bits;
        _dibWidth = width;
        _dibHeight = height;
        return true;
    }

    private void ReleaseGdiResources()
    {
        if (_memDc != IntPtr.Zero && _oldObj != IntPtr.Zero)
        {
            NativeMethods.SelectObject(_memDc, _oldObj);
            _oldObj = IntPtr.Zero;
        }
        if (_dib != IntPtr.Zero)
        {
            NativeMethods.DeleteObject(_dib);
            _dib = IntPtr.Zero;
        }
        if (_memDc != IntPtr.Zero)
        {
            NativeMethods.DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
        _dibBits = IntPtr.Zero;
        _dibWidth = 0;
        _dibHeight = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseGdiResources();
        _pixelBuffer = Array.Empty<byte>();
        GC.SuppressFinalize(this);
    }

    ~RopeBackgroundSampler()
    {
        ReleaseGdiResources();
    }
}
