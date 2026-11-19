namespace Sillshot.ScrollCapture;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Sillshot.Diagnostics;
using Sillshot.Interop;

/// <summary>
/// 长截图覆盖层（v0.5.8 重写）。
///
/// **v0.5.8 的核心变化：视觉完全对齐常规截图**。
///
/// v0.4.0 ~ v0.5.7 用的是「4 条贴选区外侧的细边框 + 独立工具条窗口」：
/// 中间物理上没有窗口，鼠标事件天然穿透。但代价是**没有常规截图那种观感**——
/// 没有暗幕、没有白色选框、看不到「我到底框了多大」。用户反馈「长截图希望能像
/// 常规截图那样有个方框」。
///
/// 现在的做法：一个普通顶层窗口，内部用暗幕打洞 + 白色选框，
/// 与 <see cref="Sillshot.Capture.CaptureOverlay"/> 完全一致的视觉语言。
///
/// **为什么不会被截进长图**：整个窗口在创建时一次性设置
/// <c>WDA_EXCLUDEFROMCAPTURE</c>（见 <see cref="ApplyToolWindow"/>），
/// BitBlt 看不到它，但用户肉眼能看到。这与 v0.5.7 的思路一致，只是把
/// 「4 个小窗」换成「1 个大窗」，排除一次就够了。
///
/// **鼠标穿透**：本来中间有窗口会挡住下层程序，导致用户没法滚动。
/// 这里靠 <c>WS_EX_TRANSPARENT | WS_EX_LAYERED</c> 让整窗鼠标穿透，
/// 滚动事件直接落到下面的目标程序，同时窗口仍然可见、仍然被排除在截图外。
/// 工具条单独用一个小窗口承接键盘与按钮。
/// </summary>
public sealed class ScrollOverlay : IDisposable
{
    /// <summary>选区边框粗细（DIP）。与常规截图一致。</summary>
    private const double SelectionThickness = 1.5;

    /// <summary>暗幕浓度：0x24 ≈ 14%，与常规截图一致（要能看清内容）。</summary>
    private const byte DimAlpha = 0x24;

    /// <summary>暗幕底色（黑）。</summary>
    private static readonly Color DimColor = Color.FromArgb(DimAlpha, 0, 0, 0);

    private Window? _selectionWindow;
    private Window? _toolbar;
    private Rectangle? _sel;
    private Border? _sizeTag;
    private TextBlock? _sizeText;
    private TextBlock? _status;
    private TextBlock? _hint;

    private Int32Rect _rectPx;
    private double _scale = 1.0;
    private bool _disposed;

    public event Action? Confirmed;
    public event Action? Cancelled;
    public event Action? AutoRequested;

    /// <summary>
    /// 是否画选区边框。保留这个开关只为回归测试与调试；
    /// 正常运行时恒为 true —— 用户明确要求「像常规截图那样有方框」。
    /// </summary>
    internal static bool ShowBorders = true;

    /// <summary>
    /// 显示覆盖层。<paramref name="rectPx"/> 是屏幕绝对物理像素矩形，
    /// <paramref name="scale"/> 是该位置的 DPI 缩放。
    /// </summary>
    public void Show(Int32Rect rectPx, double scale)
    {
        Close();
        if (!(scale > 0)) throw new ArgumentOutOfRangeException(nameof(scale));

        _rectPx = rectPx;
        _scale = scale;

        BuildSelectionWindow();
        BuildToolbar();
    }

    /// <summary>
    /// 选区窗口：**完全在选区外侧**画框，选区内一个像素都不绘制。
    ///
    /// ═══════════════════════════════════════════════════════════════
    /// v0.5.13：这里踩过一个实打实的坑，记录清楚
    /// ═══════════════════════════════════════════════════════════════
    ///
    /// 原来的做法是：窗口尺寸 == 选区，然后在窗口内沿画 1.5px 白色描边。
    /// 看起来没问题，但实测抓帧时**描边会盖住选区最外一圈内容**。
    ///
    /// 证据（真实微信，选区 580x620）：
    /// <code>
    /// 差异列 = [303, 304]   ← 只有这 2 列不同
    /// 基线像素 (0,195,117)  ← 微信绿色发送按钮
    /// 覆盖后   (250,250,250) ← 被白色描边盖白
    /// </code>
    /// 用户看到的「截图框底部的灰色总是被截图到」，就是这个。
    ///
    /// 关键认识：<c>WDA_EXCLUDEFROMCAPTURE</c> 排除的是**窗口**，
    /// 而描边画在**选区内**，它是「我们自己画在内容上的东西」，
    /// 排除机制救不了 —— 排除只能让整个窗口不出现，不能让它「半透明叠加」。
    ///
    /// 所以正确做法是**让窗口本身绝不复盖选区**：
    /// 窗口向外扩一圈（SaveMargin），所有视觉元素都画在扩出来的这一圈里。
    /// 这样选区内物理上没有任何属于我们的像素。
    /// </summary>
    private void BuildSelectionWindow()
    {
        // 向外扩出的一圈（DIP）。要装得下：白色描边 + 外侧暗边 + 一点余量
        const double SaveMargin = 6.0;

        var left = _rectPx.X / _scale - SaveMargin;
        var top = _rectPx.Y / _scale - SaveMargin;
        var w = Math.Max(1.0, _rectPx.Width / _scale) + SaveMargin * 2;
        var h = Math.Max(1.0, _rectPx.Height / _scale) + SaveMargin * 2;

        var grid = new Grid { Background = Brushes.Transparent };

        if (ShowBorders)
        {
            // 白色选框：**贴在「真实选区」的外沿**，也就是距窗口边缘 SaveMargin 处。
            // Margin 为负的 half-stroke，让描边整条落在扩出来的那一圈里。
            _sel = new Rectangle
            {
                Stroke = Brushes.White,
                StrokeThickness = SelectionThickness,
                Fill = Brushes.Transparent,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                // 描边中心正好压在选区边界线上，且整条 stroke 都在选区外侧
                Margin = new Thickness(SaveMargin - SelectionThickness / 2),
            };
            grid.Children.Add(_sel);

            // 外侧再补一圈半透明暗边，让白框在浅色背景上更清楚。
            // 它同样完全位于选区外侧。
            var halo = new Rectangle
            {
                Stroke = new SolidColorBrush(DimColor),
                StrokeThickness = 4,
                Fill = Brushes.Transparent,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(SaveMargin - SelectionThickness - 2),
            };
            grid.Children.Add(halo);
        }

        // 尺寸标签：放在**选区正上方外侧**，绝不压在内容上。
        _sizeText = new TextBlock
        {
            Text = $"{_rectPx.Width} × {_rectPx.Height}",
            Foreground = Brushes.White,
            FontSize = 11,
        };
        _sizeTag = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0, 0, 0)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            Child = _sizeText,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            // 顶到窗口最上沿 = 选区上方 SaveMargin 处，完全不侵入选区
            Margin = new Thickness(SaveMargin, 0, 0, 0),
        };
        grid.Children.Add(_sizeTag);

        _selectionWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = left,
            Top = top,
            Width = w,
            Height = h,
            Content = grid,
            // 鼠标穿透：整窗不吃任何鼠标事件，滚动直接落到下面的目标程序
            IsHitTestVisible = false,
            Focusable = false,
            // 不抢焦点（同工具条的理由：滚轮按焦点路由）
            ShowActivated = false,
        };

        _selectionWindow.Loaded += (_, _) => ApplyPassThrough(_selectionWindow);
        _selectionWindow.Show();
    }

    private void BuildToolbar()
    {
        var left = _rectPx.X / _scale;
        var top = _rectPx.Y / _scale;
        var w = _rectPx.Width / _scale;
        var h = _rectPx.Height / _scale;

        _status = new TextBlock
        {
            Text = "已抓首帧…",
            Foreground = Brushes.White,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _hint = new TextBlock
        {
            Text = "A 一键到底 · Enter 完成 · Esc 取消",
            Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
        };

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(_status);
        stack.Children.Add(_hint);

        var panel = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x1C, 0x1C, 0x22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Child = stack,
        };

        var toolbarH = 64.0;
        var toolbarW = 440.0;
        var toolbarTop = top - toolbarH - 6;
        if (toolbarTop < 0) toolbarTop = top + 8;
        var toolbarLeft = left + (w - toolbarW) / 2;
        if (toolbarLeft < 0) toolbarLeft = 0;

        _toolbar = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            // ⚠ v0.5.12：ShowActivated=false 是这次修复**真正生效**的关键。
            //
            // 只设 WS_EX_NOACTIVATE 不够：WPF 的 Window.Show() 会走
            // ShowWindow(SW_SHOW)→SetForegroundWindow，扩展样式被绕过了。
            // ShowActivated=false 让 WPF 用 SW_SHOWNOACTIVATE，
            // 工具条显示出来但**不抢焦点**，目标窗口保持前台。
            //
            // 这正是「用户在长截图里滚动，滚轮必须送到目标窗口」的前提：
            // 滚轮消息按焦点窗口路由，焦点一丢，滚轮就被 Sillshot 吞掉。
            ShowActivated = false,
            Focusable = false,
            Left = toolbarLeft,
            Top = toolbarTop,
            Width = toolbarW,
            Height = toolbarH,
            Content = panel,
        };

        _toolbar.PreviewKeyDown += OnKeyDown;
        _toolbar.Loaded += (_, _) =>
        {
            ApplyToolWindow(_toolbar);

            // ⚠ v0.5.11：**刻意不调用 Activate/Focus**。
            //
            // 原来这里调了 `_toolbar.Activate(); _toolbar.Focus();`，
            // 目的是让工具条收键盘。但它带来一个致命副作用：
            //
            //   工具条一旦激活，**目标窗口就失去焦点**，
            //   而滚轮消息是按**焦点窗口**路由的（不是按光标位置）。
            //   于是用户滚动时光标明明在记事本上，滚轮却被 Sillshot 吞掉，
            //   目标窗口一动不动 —— 实测长截图期间画面 100% 静止。
            //
            // A / Enter / Esc 由 ScrollKeyboardHook（WH_KEYBOARD_LL 全局钩子）负责，
            // 它不依赖焦点，因此工具条完全不需要抢焦点。
            // 保持目标窗口是前台窗口，滚轮才能正确落到它身上。
        };
        _toolbar.Show();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; Confirmed?.Invoke(); }
        else if (e.Key == Key.Escape) { e.Handled = true; Cancelled?.Invoke(); }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            AutoRequested?.Invoke();
        }
    }

    /// <summary>
    /// 选区窗口：不进 Alt+Tab、鼠标穿透、且**对截图不可见**。
    ///
    /// 三个扩展样式缺一不可：
    /// - <c>WS_EX_TOOLWINDOW</c>：不占 Alt+Tab
    /// - <c>WS_EX_TRANSPARENT</c>：鼠标事件穿透到下层（用户才能滚动目标程序）
    /// - <c>WS_EX_LAYERED</c>：TRASNPARENT 的前提，且分层的窗口才能稳定被 DWM 排除
    ///
    /// 再加 <c>WDA_EXCLUDEFROMCAPTURE</c>：BitBlt 抓不到它，但用户看得见。
    /// 这就是「用常规截图那样的方框，但方框不会出现在长图里」的实现方式。
    /// </summary>
    private static void ApplyPassThrough(Window win)
    {
        try
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return;

            var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TOOLWINDOW;
            ex |= NativeMethods.WS_EX_TRANSPARENT;
            ex |= NativeMethods.WS_EX_LAYERED;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

            WindowCaptureExclusion.ExcludeFromCapture(hwnd);
        }
        catch (Exception ex) { Log.Error("设置选区窗口样式失败", ex); }
    }

    /// <summary>
    /// 工具条：不进 Alt+Tab、对截图不可见、**且永不获取焦点**（v0.5.11）。
    ///
    /// 加 <c>WS_EX_NOACTIVATE</c> 是这次修复的另一半：即使某条路径让工具条被点到，
    /// 它也不会把焦点从目标窗口抢走，滚轮路由不会被破坏。
    ///
    /// 按键靠 <see cref="ScrollKeyboardHook"/> 的全局钩子收，与焦点无关。
    /// </summary>
    private static void ApplyToolWindow(Window win)
    {
        try
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return;
            var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TOOLWINDOW;
            ex |= NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

            WindowCaptureExclusion.ExcludeFromCapture(hwnd);
        }
        catch (Exception ex) { Log.Error("设置覆盖层扩展样式失败", ex); }
    }

    public void UpdateStatus(string text) { if (_status is not null) _status.Text = text; }

    public void UpdateHint(string text) { if (_hint is not null) _hint.Text = text; }

    /// <summary>
    /// 抓帧前隐藏浮层（保留接口，v0.5.8 起默认不再调用）。
    ///
    /// v0.5.7 已经证明「每 30ms 藏一次」会造成闪烁与卡顿，所以正常运行路径
    /// 只依赖 <c>WDA_EXCLUDEFROMCAPTURE</c>。这个接口留给排障：
    /// 万一某台机器上排除失效，把 <see cref="UseHideFallback"/> 打开即可退回老办法。
    /// </summary>
    internal static bool UseHideFallback = false;

    public void HideForCapture()
    {
        if (!UseHideFallback) return;
        try { if (_selectionWindow is not null) _selectionWindow.Visibility = Visibility.Hidden; } catch { }
        try { if (_toolbar is not null) _toolbar.Visibility = Visibility.Hidden; } catch { }
    }

    /// <summary>抓帧结束后恢复浮层显示（与 <see cref="HideForCapture"/> 配对）。</summary>
    public void RestoreAfterCapture()
    {
        if (!UseHideFallback) return;
        try { if (_selectionWindow is not null) _selectionWindow.Visibility = Visibility.Visible; } catch { }
        try { if (_toolbar is not null) _toolbar.Visibility = Visibility.Visible; } catch { }
    }

    public void Close()
    {
        if (_toolbar is not null) { try { _toolbar.Close(); } catch { } _toolbar = null; }
        if (_selectionWindow is not null) { try { _selectionWindow.Close(); } catch { } _selectionWindow = null; }
        _sel = null;
        _sizeTag = null;
        _sizeText = null;
        _status = null;
        _hint = null;
    }

    public void Dispose() { if (_disposed) return; _disposed = true; Close(); }
}
