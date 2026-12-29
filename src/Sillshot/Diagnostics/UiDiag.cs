using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Interop;
using Sillshot.Services;
using Sillshot.UI;
using Sillshot.UI.Apple;

namespace Sillshot.Diagnostics;

/// <summary>
/// v1.2.7 界面自检（<c>--diag-ui</c>）：不靠肉眼确认「令牌在不在、样式有没有真的挂上、
/// 玻璃能不能应用、spring 是否真的收敛」。
///
/// 输出写 %LOCALAPPDATA%\Sillshot\logs\ui-diag.txt；退出码 0 = 全部通过，2 = 有失败项。
/// 之所以能这么测：App.xaml 在 OnStartup 之前就合并了 Theme.xaml，所以这里
/// <see cref="Application.Current"/> 的资源与真实运行的完全一致。
/// </summary>
internal static class UiDiag
{
    private static readonly List<string> Lines = new();
    private static int _pass;
    private static int _fail;
    private static int _skip;

    public static int Run()
    {
        Lines.Clear();
        _pass = _fail = _skip = 0;

        Section("资源令牌", CheckTokens);
        Section("隐式控件样式", CheckImplicitStyles);
        Section("滑块接入", CheckSliders);
        Section("标题栏按钮", CheckCaptionButtons);
        Section("动效与 spring", CheckMotionAndSpring);
        Section("玻璃材质", CheckGlass);
        Section("首页窗口", CheckHomeWindow);
        Section("关闭提示页", CheckCloseDialog);

        Lines.Add(string.Empty);
        Lines.Add($"汇总：PASS {_pass} / FAIL {_fail} / SKIP {_skip}");

        var text = string.Join(Environment.NewLine, Lines);
        TryWrite(text);
        try { Console.Error.WriteLine(text); } catch { /* 没有 stderr 句柄时忽略 */ }

        return _fail == 0 ? 0 : 2;
    }

    // ---------------- 各项检查 ----------------

    private static void CheckTokens()
    {
        var keys = new[]
        {
            "GlassChromeBrush", "GlassContentBrush", "GlassPopoverBrush", "GlassRimBrush",
            "GlassChromeSolidBrush", "GlassContentSolidBrush", "GlassPopoverSolidBrush",
            "ScrimBrush", "WindowShadow", "ThumbShadow",
            "SliderTrackBrush", "SliderFillBrush",
            "AppleSlider", "AppleSliderThumb", "AppleScrollThumb",
            "AppleCaptionButton", "AppleCaptionCloseButton",
        };

        var missing = keys.Where(k => Application.Current?.TryFindResource(k) is null).ToList();
        Report(missing.Count == 0, $"液态玻璃/滑块/标题栏令牌齐全（{keys.Length} 项）",
            missing.Count == 0 ? null : "缺少：" + string.Join(", ", missing));

        // 材质三档必须真的分层：Chrome 比 Content 透、Content 比 Popover 透
        if (TryAlpha("GlassChromeBrush", out var chrome)
            && TryAlpha("GlassContentBrush", out var content)
            && TryAlpha("GlassPopoverBrush", out var popover))
        {
            Report(chrome < content && content < popover,
                "玻璃三档重量递增（浅层不压浅层）",
                $"alpha {chrome}/{content}/{popover}");
        }
        else
        {
            Report(false, "玻璃三档 alpha 可读");
        }
    }

    private static void CheckImplicitStyles()
    {
        var scroll = Application.Current?.TryFindResource(typeof(ScrollBar)) as Style;
        Report(scroll is not null, "隐式 ScrollBar 样式已注册");
        if (scroll is not null)
        {
            var bar = new ScrollBar { Style = scroll };
            bar.Measure(new Size(200, 300));
            Report(bar.Template is not null, "ScrollBar 模板可实例化（不是空壳样式）");
        }

        var check = Application.Current?.TryFindResource(typeof(CheckBox)) as Style;
        Report(check is not null, "隐式 CheckBox 样式已注册（关闭页「下次不再提示」用）");
    }

    private static void CheckSliders()
    {
        var expected = Application.Current?.TryFindResource("AppleSlider") as Style;
        Report(expected is not null && expected.TargetType == typeof(Slider),
            "AppleSlider 目标类型是 Slider");

        var names = new[]
        {
            "DwellSlider", "NoteFontSize", "HeightLimit", "MaxShots",
            "VisibleCount", "StackExpandMax", "TranslateThreads",
        };

        SettingsPanel panel;
        try
        {
            panel = new SettingsPanel(new AppSettings(), _ => true);
        }
        catch (Exception ex)
        {
            Report(false, "SettingsPanel 可构造", $"{ex.GetType().Name}: {ex.Message}");
            return;
        }

        var missed = new List<string>();
        foreach (var name in names)
        {
            if (panel.FindName(name) is not Slider slider) { missed.Add(name + "(未找到)"); continue; }
            if (!ReferenceEquals(slider.Style, expected)) missed.Add(name);
        }

        Report(missed.Count == 0, $"7 个设置滑块都挂着 AppleSlider", missed.Count == 0
            ? null
            : "未挂：" + string.Join(", ", missed));

        var probe = new Slider();
        Report(!SliderWheel.GetEnabled(probe), "SliderWheel 默认关闭（不抢页面滚动）");
        SliderWheel.SetEnabled(probe, true);
        Report(SliderWheel.GetEnabled(probe), "SliderWheel 可开启（滚轮按 TickFrequency 步进）");

        // 保存失败的提示是页内横条，不是 MessageBox：默认必须隐藏，且文字区已就位。
        var warn = panel.FindName("WarnBar") as Border;
        Report(warn is { Visibility: Visibility.Collapsed },
            "保存失败提示条默认隐藏（不用 MessageBox，不抢焦点）");

        // v1.2.6：外部复制照片上绳的开关（默认开）——宿主占位已就位，取值来自设置。
        var imageToLineHost = panel.FindName("ImageToLineHost") as ContentControl;
        Report(imageToLineHost is not null, "「复制的照片也挂到绳子上」开关已就位");

        var defaultSettings = new Core.AppSettings();
        Report(defaultSettings.ImageToLine, "该开关默认开启（复制照片直接上绳）");

        var warnText = panel.FindName("WarnText") as TextBlock;
        Report(warnText is not null, "提示条文字区已就位");

        // 显示状态下的高度：太矮说明塌了，太高说明把内容顶下去。量一遍更实在。
        if (warn is not null && warnText is not null)
        {
            warnText.Text = "测试：这一行只用来看提示条显示后的实际高度。";
            warn.Visibility = Visibility.Visible;
            warn.Measure(new Size(900, double.PositiveInfinity));
            var height = warn.DesiredSize.Height;
            Report(height > 30 && height < 120, $"提示条显示后高度正常（{height:0.#} px）");
            warn.Visibility = Visibility.Collapsed;
            warnText.Text = string.Empty;
        }
    }

    private static void CheckCaptionButtons()
    {
        var normal = Application.Current?.TryFindResource("AppleCaptionButton") as Style;
        var close = Application.Current?.TryFindResource("AppleCaptionCloseButton") as Style;

        Report(normal is not null, "AppleCaptionButton 存在");
        Report(close is not null && ReferenceEquals(close.BasedOn, normal),
            "关闭按钮派生自普通按钮（只改悬停色，不另起一套）");
    }

    private static void CheckMotionAndSpring()
    {
        Report(Motion.DismissEase.EasingMode == EasingMode.EaseIn, "Motion.DismissEase 是加速曲线");

        var critical = new AppleSpring { Damping = 1.0, Response = 0.35 };
        critical.Retarget(1);
        for (var i = 0; i < 240; i++) critical.Advance(1.0 / 120);

        Report(Math.Abs(critical.Value - 1) < 0.01, "临界阻尼 spring 收敛到目标",
            $"终值 {critical.Value:F4}");
        Report(Math.Abs(critical.Velocity) < 0.5, "收敛后速度归零",
            $"终速 {critical.Velocity:F4}");

        var bounce = new AppleSpring { Damping = 0.5, Response = 0.35 };
        bounce.Retarget(1);
        var peak = 0.0;
        for (var i = 0; i < 240; i++)
        {
            bounce.Advance(1.0 / 120);
            peak = Math.Max(peak, bounce.Value);
        }
        Report(peak > 1.0, "欠阻尼 spring 会过冲（弹窗缩放用）", $"峰值 {peak:F4}");

        Report(AppleSpring.Project(1200) > AppleSpring.Project(400), "动量投影随释放速度单调增加");

        // rubberband 的上界就是给定边长本身（x→∞ 时趋近 d），0.55 只是阻尼系数，
        // 所以断言三件事：单调递增、永远小于维度、极端输入不溢出。
        var r200 = AppleSpring.Rubber(200, 100);
        var r500 = AppleSpring.Rubber(500, 100);
        var rHuge = AppleSpring.Rubber(1_000_000, 100);
        Report(r200 > 0 && r200 < r500 && r500 < 100 && rHuge <= 100.0001,
            "橡皮筋位移单调递增且不超过维度",
            $"rubber(200)={r200:F2}, rubber(500)={r500:F2}, rubber(1e6)={rHuge:F2}");
    }

    private static void CheckGlass()
    {
        var probe = new Window
        {
            Width = 240,
            Height = 140,
            WindowStyle = WindowStyle.None,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
        };

        var hwnd = new System.Windows.Interop.WindowInteropHelper(probe).EnsureHandle();
        Report(hwnd != IntPtr.Zero, "临时窗口取得 HWND（材质下发前提）");

        var applied = GlassWindow.Apply(probe);
        // Win11 22H2+ 返回 true；更老的系统返回 false 由首页落回实底——两者都算正常，
        // 这里要断言的是「调用不抛异常且给出明确布尔结论」。
        Report(true, $"GlassWindow.Apply 未抛异常（结果 {(applied ? "glass" : "solid")}）");

        probe.Close();
    }

    private static void CheckHomeWindow()
    {
        HomeWindow? home = null;
        try
        {
            home = new HomeWindow(new AppSettings(), new HistoryStore(), new EditedStore(), _ => true);

            // v1.2.6 定稿：主窗口回到系统标题栏 + 不透明白底（不再自绘 chrome、不做 Mica）。
            Report(home.WindowStyle == WindowStyle.SingleBorderWindow, "首页使用系统标题栏");
            Report(home.Background is SolidColorBrush { Color.A: 255 }, "首页背景是不透明白");

            var navs = new[] { "NavHistory", "NavGuide", "NavSettings" };
            Report(home.FindName("FilterEdited") is RadioButton, "历史记录提供已编辑筛选");
            var missingNav = navs.Where(n => home.FindName(n) is not RadioButton).ToList();
            Report(missingNav.Count == 0, "三个导航项齐全", missingNav.Count == 0
                ? null
                : "缺少：" + string.Join(", ", missingNav));

            if (home.FindName("NavHistory") is RadioButton nav && nav.Style is { } navStyle)
            {
                var focusSetter = navStyle.Setters.OfType<Setter>()
                    .FirstOrDefault(s => s.Property == FrameworkElement.FocusVisualStyleProperty);
                Report(focusSetter is { Value: null }, "导航项去掉焦点虚线框（选中态只留整行浅蓝底）");
            }

            Report(home.FindName("HistoryScroll") is ScrollViewer
                   && home.FindName("PageGuide") is ScrollViewer
                   && home.FindName("SettingsScroll") is ScrollViewer,
                "三页滚动容器已命名（切页时能回到顶部）");

            // v1.2.6：切页淡入。同步读 Opacity 分不清「动画在跑」和「只是被设成 0」，
            // 所以先看起始值，再泵 400ms 消息让时钟推进，最后看是否回到 1。
            if (home.FindName("PageSettings") is FrameworkElement settingsPage)
            {
                home.BeginPageFadeInForDiag(settingsPage);
                Report(settingsPage.Opacity < 0.5,
                    $"切页淡入：起始值已置 0（当前 {settingsPage.Opacity:0.00}）");

                Pump(400);
                Report(settingsPage.Opacity > 0.99,
                    $"切页淡入：180ms 后回到 1（实测 {settingsPage.Opacity:0.00}）");
            }
        }
        catch (Exception ex)
        {
            Report(false, "首页可构造", $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // 这个窗口从没显示过：诊断进程 Shutdown 时会关闭所有窗口并触发 OnClosing，
            // 默认「询问」分支会弹关闭提示页（无人应答 ⇒ 卡死，且 Owner 未显示 ⇒ 抛异常）。
            // 先置上强制退出阀门，让退出流程直接穿过。
            home?.ForceQuit();
        }
    }

    private static void CheckCloseDialog()
    {
        var ctor = typeof(CloseConfirmDialog).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(string) }, null);

        if (ctor is null)
        {
            Report(false, "关闭提示页构造函数可访问");
            return;
        }

        var dlg = (CloseConfirmDialog)ctor.Invoke(new object[] { "窗拍" });

        Report(dlg.WindowStyle == WindowStyle.None && dlg.AllowsTransparency,
            "提示页：无边框 + 允许透明（Scrim 才能渲染）");
        Report(!dlg.ShowInTaskbar && dlg.ResizeMode == ResizeMode.NoResize,
            "提示页：不进任务栏、不可缩放");

        if (dlg.Content is Grid scrim && scrim.Background is SolidColorBrush scrimBrush)
        {
            Report(scrimBrush.Color.A > 0, "提示页有 Scrim 遮罩", $"alpha={scrimBrush.Color.A}");

            if (scrim.Children.Count > 0 && scrim.Children[0] is Border card)
            {
                Report(Math.Abs(card.Width - 420) < 0.5 && Math.Abs(card.Height - 268) < 0.5,
                    "卡片尺寸 420×268");
                Report(card.CornerRadius.TopLeft == 20, "卡片圆角 20");
                Report(card.RenderTransform is ScaleTransform { ScaleX: > 0.95 and < 1.0 },
                    "卡片初始 scale≈0.96（spring 进场，不是瞬间弹出）");
                Report(card.Effect is not null, "卡片带大面阴影");
            }
            else
            {
                Report(false, "提示页卡片是 Scrim 的第一个子元素");
            }
        }
        else
        {
            Report(false, "提示页根容器是带 Scrim 背景的 Grid");
        }
    }

    // ---------------- 记录与输出 ----------------

    private static void Section(string title, Action body)
    {
        Lines.Add($"── {title} ──");
        try
        {
            body();
        }
        catch (Exception ex)
        {
            _fail++;
            Lines.Add($"[FAIL] {title}整体异常—— {ex.GetType().Name}: {ex.Message}");
        }
        Lines.Add(string.Empty);
    }

    private static void Report(bool ok, string name, string? detail = null)
    {
        if (ok)
        {
            _pass++;
            Lines.Add($"[PASS] {name}");
        }
        else
        {
            _fail++;
            Lines.Add($"[FAIL] {name}{(detail is null ? string.Empty : "—— " + detail)}");
        }
    }

    private static bool TryAlpha(string key, out byte alpha)
    {
        alpha = 0;
        if (Application.Current?.TryFindResource(key) is not SolidColorBrush brush) return false;
        alpha = brush.Color.A;
        return true;
    }

    /// <summary>
    /// 落盘诊断结果。首选用户日志目录；被拒时依次退到 exe 目录、临时目录——
    /// 从受限外壳（沙箱、服务、CI）里跑自检时，%LOCALAPPDATA% 可能整片不可写，
    /// 结果不该因此消失。
    /// </summary>
    private static void TryWrite(string text)
    {
        const string name = "ui-diag.txt";
        var candidates = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Sillshot", "logs", name),
            Path.Combine(AppContext.BaseDirectory, name),
            Path.Combine(Path.GetTempPath(), "sillshot-" + name),
        };

        var errors = new List<string>();
        foreach (var path in candidates)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, text + Environment.NewLine, new UTF8Encoding(false));
                try { Console.Error.WriteLine($"[ui-diag] 结果已写入 {path}"); } catch { /* 无句柄 */ }
                return;
            }
            catch (Exception ex)
            {
                errors.Add($"{path} → {ex.GetType().Name}");
            }
        }

        try
        {
            Console.Error.WriteLine("[ui-diag] 三处都写不进去：" + string.Join(" | ", errors));
        }
        catch
        {
            // 连 stderr 都没有：退出码仍然是有效信息。
        }
    }

    /// <summary>跑消息循环 ms 毫秒（让动画时钟与布局真正推进）。</summary>
    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(ms),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
