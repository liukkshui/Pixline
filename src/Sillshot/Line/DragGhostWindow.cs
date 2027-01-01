using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Interop;
using Sillshot.UI.Apple;

namespace Sillshot.Line;

/// <summary>
/// 向下拖出时的轻量透明虚影窗口：
/// - WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW：鼠标 100% 穿透、绝不抢焦点、不进任务栏或 Alt+Tab；
/// - 拖拽开始时复用一次轻量缩略视觉内容（不读原图、不每帧重绘 BitmapSource、不带夹子与绳子）；
/// - 直接按当前光标所在显示器的真实 DPI 计算物理位置，零滞后、跨屏混 DPI 不跳回主屏；
/// - 仅对倾斜角（±4°）、出现/淡出与失败回弹应用克制动画，拖完即销毁绝不残留。
/// </summary>
public sealed class DragGhostWindow : Window
{
    private const double ShadowMarginDip = 18.0;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private readonly double _cardWidthDip;
    private readonly double _cardHeightDip;
    private readonly double _grabOffsetDipX;
    private readonly double _grabOffsetDipY;

    private readonly Grid _host;
    private readonly ScaleTransform _scale;
    private readonly RotateTransform _tilt;
    private readonly DispatcherTimer _tiltDecayTimer;

    private int _lastCursorPxX;
    private int _lastCursorPxY;
    private long _lastMoveTickMs;
    private double _targetTiltDeg;
    private double _currentTiltDeg;
    private bool _hasMoveSample;
    private bool _closing;

    public DragGhostWindow(
        UIElement cardVisualSnapshot,
        double cardWidthDip,
        double cardHeightDip,
        double grabOffsetDipX,
        double grabOffsetDipY,
        int startCursorPxX,
        int startCursorPxY)
    {
        _cardWidthDip = Math.Max(40, cardWidthDip);
        _cardHeightDip = Math.Max(32, cardHeightDip);
        _grabOffsetDipX = Math.Clamp(grabOffsetDipX, 0, _cardWidthDip);
        _grabOffsetDipY = Math.Clamp(grabOffsetDipY, 0, _cardHeightDip);

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        IsHitTestVisible = false;
        Focusable = false;
        Width = _cardWidthDip + ShadowMarginDip * 2;
        Height = _cardHeightDip + ShadowMarginDip * 2;

        _scale = new ScaleTransform(0.96, 0.96);
        _tilt = new RotateTransform(0);

        var cardShell = new Border
        {
            Width = _cardWidthDip,
            Height = _cardHeightDip,
            CornerRadius = new CornerRadius(10),
            ClipToBounds = false,
            Child = cardVisualSnapshot,
            Effect = new DropShadowEffect
            {
                BlurRadius = 22,
                ShadowDepth = 6,
                Direction = 270,
                Opacity = 0.28,
                Color = Colors.Black,
            },
        };

        _host = new Grid
        {
            Margin = new Thickness(ShadowMarginDip),
            Opacity = LineMotionProfile.GhostOpacity,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new TransformGroup { Children = { _scale, _tilt } },
            Children = { cardShell },
        };
        Content = _host;

        // 仅在有效拖拽期间按 30ms 轻节奏让倾斜角平滑回正（停止移动即自动归零），关闭时立即 Stop
        _tiltDecayTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(24),
        };
        _tiltDecayTimer.Tick += OnTiltTick;

        SourceInitialized += (_, _) =>
        {
            ApplyClickThroughWindowStyles();
            PositionAtCursor(startCursorPxX, startCursorPxY);
        };
        Closed += (_, _) => _tiltDecayTimer.Stop();
    }

    /// <summary>显示虚影并播放 120ms 轻盈出现动画（不激活窗口）。</summary>
    public void ShowGhost(int cursorPxX, int cursorPxY)
    {
        if (_closing) return;
        _lastCursorPxX = cursorPxX;
        _lastCursorPxY = cursorPxY;
        _lastMoveTickMs = Environment.TickCount64;
        _hasMoveSample = true;

        Show();
        UpdateLayout();
        PositionAtCursor(cursorPxX, cursorPxY);

        bool reduced = Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        int durMs = LineMotionProfile.EffectiveDurationMs(LineMotionProfile.GhostFadeInMs, reduced);
        if (durMs <= 0)
        {
            _host.Opacity = LineMotionProfile.GhostOpacity;
            _scale.ScaleX = LineMotionProfile.GhostScale;
            _scale.ScaleY = LineMotionProfile.GhostScale;
        }
        else
        {
            var dur = TimeSpan.FromMilliseconds(durMs);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            _host.BeginAnimation(OpacityProperty, new DoubleAnimation(0.68, LineMotionProfile.GhostOpacity, dur) { EasingFunction = ease });
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, LineMotionProfile.GhostScale, dur) { EasingFunction = ease });
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, LineMotionProfile.GhostScale, dur) { EasingFunction = ease });
        }

        // GiveFeedback can be coalesced by OLE, including outside the source HWND.
        _tiltDecayTimer.Start();
    }

    /// <summary>在原生拖放 GiveFeedback 中零滞后跟随鼠标物理位置，并更新惯性倾斜目标。</summary>
    public void UpdateAtCursor(int cursorPxX, int cursorPxY)
    {
        if (_closing) return;

        long now = Environment.TickCount64;
        if (_hasMoveSample)
        {
            double dtSec = Math.Max(0.008, (now - _lastMoveTickMs) / 1000.0);
            double dpi = Interop.Dpi.ScaleAt(cursorPxX, cursorPxY);
            double vxDip = ((cursorPxX - _lastCursorPxX) / dpi) / dtSec;
            bool reduced = Motion.Reduced || !SystemParameters.ClientAreaAnimation;
            _targetTiltDeg = LineDragEngine.ComputeGhostTiltAngle(vxDip, reduced);
        }

        _lastCursorPxX = cursorPxX;
        _lastCursorPxY = cursorPxY;
        _lastMoveTickMs = now;
        _hasMoveSample = true;

        PositionAtCursor(cursorPxX, cursorPxY);
    }

    /// <summary>
    /// 拖放结束关闭虚影：
    /// - accepted == true：快速 120ms 淡出销毁；
    /// - accepted == false（失败或 Esc 取消）：180ms 平滑飞回原卡片位置并淡出销毁。
    /// </summary>
    public void FinishAndClose(bool accepted, int? originScreenPxX = null, int? originScreenPxY = null)
    {
        if (_closing) return;
        _closing = true;
        _tiltDecayTimer.Stop();
        _host.BeginAnimation(OpacityProperty, null);

        bool reduced = Motion.Reduced || !SystemParameters.ClientAreaAnimation;
        if (reduced || !IsVisible)
        {
            ForceCloseImmediate();
            return;
        }

        if (accepted || originScreenPxX is null || originScreenPxY is null)
        {
            var dur = TimeSpan.FromMilliseconds(LineMotionProfile.GhostFadeOutMs);
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var fade = new DoubleAnimation(_host.Opacity, 0, dur) { EasingFunction = ease };
            fade.Completed += (_, _) => ForceCloseImmediate();
            _host.BeginAnimation(OpacityProperty, fade);
            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(_scale.ScaleX, 0.94, dur) { EasingFunction = ease });
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(_scale.ScaleY, 0.94, dur) { EasingFunction = ease });
            return;
        }

        // 取消或外部拒绝：平滑回弹飞回原卡片位置（180ms）并淡出
        int startX = _lastCursorPxX;
        int startY = _lastCursorPxY;
        int targetX = originScreenPxX.Value;
        int targetY = originScreenPxY.Value;
        long animStart = Environment.TickCount64;
        double durMs = LineMotionProfile.CancelReturnMs;

        var returnTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        returnTimer.Tick += (_, _) =>
        {
            double t = Math.Clamp((Environment.TickCount64 - animStart) / durMs, 0.0, 1.0);
            double easeOut = 1.0 - Math.Pow(1.0 - t, 3.0);
            int curX = (int)Math.Round(startX + (targetX - startX) * easeOut);
            int curY = (int)Math.Round(startY + (targetY - startY) * easeOut);
            PositionAtCursor(curX, curY);
            _host.Opacity = LineMotionProfile.GhostOpacity * (1.0 - easeOut);
            _tilt.Angle = _currentTiltDeg * (1.0 - easeOut);

            if (t >= 1.0)
            {
                returnTimer.Stop();
                ForceCloseImmediate();
            }
        };
        returnTimer.Start();
    }

    public void ForceCloseImmediate()
    {
        _closing = true;
        _tiltDecayTimer.Stop();
        try { Close(); }
        catch { }
    }

    private void OnTiltTick(object? sender, EventArgs e)
    {
        if (_closing)
        {
            _tiltDecayTimer.Stop();
            return;
        }

        if (NativeMethods.GetCursorPos(out var cursor) &&
            (cursor.X != _lastCursorPxX || cursor.Y != _lastCursorPxY))
            UpdateAtCursor(cursor.X, cursor.Y);
        // 鼠标停住超过 60ms 后目标倾斜回正至 0°
        if (Environment.TickCount64 - _lastMoveTickMs > 60)
            _targetTiltDeg = 0.0;

        _currentTiltDeg += (_targetTiltDeg - _currentTiltDeg) * 0.28;
        if (Math.Abs(_currentTiltDeg) < 0.05 && Math.Abs(_targetTiltDeg) < 0.05)
            _currentTiltDeg = 0.0;

        _tilt.Angle = _currentTiltDeg;
    }

    private void PositionAtCursor(int cursorPxX, int cursorPxY)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        double scale = Interop.Dpi.ScaleAt(cursorPxX, cursorPxY);
        var bounds = LineDragEngine.ComputeGhostPhysicalBounds(
            cursorPxX,
            cursorPxY,
            _grabOffsetDipX + ShadowMarginDip,
            _grabOffsetDipY + ShadowMarginDip,
            _cardWidthDip + ShadowMarginDip * 2,
            _cardHeightDip + ShadowMarginDip * 2,
            scale);

        NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HWND_TOPMOST,
            bounds.X,
            bounds.Y,
            bounds.WidthPx,
            bounds.HeightPx,
            NativeMethods.SWP_NOACTIVATE);
    }

    private void ApplyClickThroughWindowStyles()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
