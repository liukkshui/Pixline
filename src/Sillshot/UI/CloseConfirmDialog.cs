using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Sillshot.UI.Apple;

namespace Sillshot.UI;

/// <summary>关闭选择的结果。</summary>
public enum CloseChoice
{
    /// <summary>取消关闭（回到程序）。</summary>
    Cancel,

    /// <summary>收起到托盘，程序继续运行。</summary>
    MinimizeToTray,

    /// <summary>直接退出程序。</summary>
    Exit,
}

/// <summary>
/// 「关闭时要怎么做」提示页（v1.0 起 / v1.2.4 苹果化 / v1.2.7 液态玻璃重做）。
///
/// 用户要求：每一次关闭时带选择窗口，并且有「下次不再提示」。
/// 为什么不用 MessageBox：它只能放按钮，放不下勾选框，三个选项的文案也有语义。
///
/// v1.2.7 设计（对齐方案「提示页」一节）：
/// - 无边框 + 允许透明，窗口尺寸与父窗口一致 → 整片 Scrim 把首页压暗，视线落到卡片上。
/// - 卡片 420×268、20 圆角、浮层材质、大面阴影；可拖动，点 Scrim 不关闭（避免误触丢掉选择）。
/// - 进入用 spring（damping 0.78 / response 0.28）：0.96→1 缩放 + 淡入，比 fixed-duration 有阻尼感。
/// - 退出 80ms 加速淡出后再关窗，模态对话框也不会「啪」地消失。
/// </summary>
public sealed class CloseConfirmDialog : Window
{
    private const double CardWidth = 420;
    private const double CardHeight = 268;

    private readonly Border _card;
    private readonly ScaleTransform _cardScale;

    private CloseChoice _choice = CloseChoice.Cancel;
    private bool _closing;

    private CloseConfirmDialog(string appName)
    {
        Title = appName;
        Width = CardWidth;
        Height = CardHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        // 卡片：20 圆角浮层材质 + 大面阴影。透明窗口下无法真正模糊，用不透明浮层白面保证文字锐利。
        _cardScale = new ScaleTransform(0.96, 0.96);
        _card = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            Background = (Brush)Application.Current.FindResource("GlassPopoverSolidBrush"),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x22, 0x00, 0x00, 0x00)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(26, 24, 26, 22),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _cardScale,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Effect = (System.Windows.Media.Effects.Effect)Application.Current.FindResource("WindowShadow"),
            Opacity = 0,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 标题
        root.Children.Add(new TextBlock
        {
            Text = "关闭窗拍",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = Tokens.TextPrimary,
        });

        // 说明
        var hint = new TextBlock
        {
            Text = "收起到托盘可以继续用热键截图；退出会停止所有功能。",
            FontSize = 13,
            Foreground = Tokens.TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Margin = new Thickness(0, 8, 0, 0),
        };
        Grid.SetRow(hint, 1);
        root.Children.Add(hint);

        // 两个选项（单选，iOS 式列表行：整行可点、选中行染蓝底）
        var options = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var tray = MakeOption("收起到托盘继续运行", isChecked: true);
        var exit = MakeOption("直接退出程序", isChecked: false);
        options.Children.Add(tray);
        options.Children.Add(exit);
        Grid.SetRow(options, 2);
        root.Children.Add(options);

        // 「下次不再提示」+ 按钮
        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        RememberBox = new CheckBox
        {
            Content = "下次不再提示",
            VerticalAlignment = VerticalAlignment.Center,
        };
        footer.Children.Add(RememberBox);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var ok = new Button
        {
            Content = "确定", Width = 88, Height = 32, IsDefault = true,
            Style = Tokens.PrimaryButtonStyle,
        };
        var cancel = new Button
        {
            Content = "取消", Width = 88, Height = 32,
            Margin = new Thickness(10, 0, 0, 0), IsCancel = true,
            Style = Tokens.SecondaryButtonStyle,
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(buttons);

        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        _card.Child = root;

        // Scrim 铺满窗口：把首页整体压暗，卡片是唯一焦点
        Content = new Grid
        {
            Background = (Brush)Application.Current.FindResource("ScrimBrush"),
            Children = { _card },
        };

        // 卡片可拖：无边框窗口没有系统拖拽区，只能自己接管
        _card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            try { DragMove(); } catch (InvalidOperationException) { }
        };

        ok.Click += (_, _) => Dismiss(
            tray.IsChecked == true ? CloseChoice.MinimizeToTray : CloseChoice.Exit, true);

        cancel.Click += (_, _) => Dismiss(CloseChoice.Cancel, false);

        Loaded += OnLoaded;
    }

    /// <summary>用户是否勾了「下次不再提示」。</summary>
    public bool Remember { get; private set; }

    private CheckBox RememberBox { get; }

    private AppleSpring? _enterSpring;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        // spring 进入：0 → 1 映射成 0.96 → 1 缩放与 0 → 1 不透明度。
        // 用 spring 而不是 fixed-duration，是为了让缩放带一点阻尼收束感（方案 L3 层）。
        var spring = Springs.Make(0.78, 0.28);
        _enterSpring = spring;
        spring.Retarget(1);
        SpringLoop.Drive(spring, v =>
        {
            var scale = 0.96 + (0.04 * v);
            _cardScale.ScaleX = scale;
            _cardScale.ScaleY = scale;
            _card.Opacity = Math.Clamp(v, 0, 1);
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_enterSpring is not null)
        {
            SpringLoop.Stop(_enterSpring);
            _enterSpring = null;
        }
        base.OnClosed(e);
    }

    /// <summary>
    /// 退出：80ms 加速淡出，动画结束后再交 DialogResult。
    /// 模态对话框直接关会显得很硬；但也不能无限等待，所以用 _closing 挡住重复触发。
    /// </summary>
    private void Dismiss(CloseChoice choice, bool result)
    {
        if (_closing) return;
        _closing = true;
        _choice = choice;

        var fade = new DoubleAnimation(0, Motion.Dur(80));
        fade.Completed += (_, _) =>
        {
            try { DialogResult = result; }
            catch (InvalidOperationException) { Close(); }
        };
        _card.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// iOS 式选项行：整行可点（点文字任意处都切换），44px 高，
    /// 选中 = 浅蓝底 + 蓝点，未选中 = 透明底。悬停轻浮起。
    /// 替代 v1.0 的裸 RadioButton——裸控件点小圆圈太难命中。
    /// </summary>
    private static RadioButton MakeOption(string text, bool isChecked)
    {
        var rb = new RadioButton
        {
            Content = text,
            GroupName = "CloseChoice",
            IsChecked = isChecked,
            FontSize = 13,
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
        };
        rb.Template = MakeOptionTemplate();
        return rb;
    }

    private static ControlTemplate MakeOptionTemplate()
    {
        const string template =
            """
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             TargetType="RadioButton">
                <Border x:Name="Bg" Background="Transparent" CornerRadius="9"
                        Margin="0,0,0,8" Padding="14,0">
                    <Grid Height="44">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="Auto"/>
                            <ColumnDefinition Width="*"/>
                        </Grid.ColumnDefinitions>
                        <Ellipse x:Name="Dot" Grid.Column="0" Width="9" Height="9"
                                 Fill="#0A84FF" Visibility="Hidden"
                                 VerticalAlignment="Center" Margin="0,0,12,0"/>
                        <ContentPresenter Grid.Column="1" VerticalAlignment="Center"
                                          RecognizesAccessKey="True"/>
                    </Grid>
                </Border>
                <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True">
                        <Setter TargetName="Bg" Property="Background" Value="#F2F2F7"/>
                    </Trigger>
                    <Trigger Property="IsChecked" Value="True">
                        <Setter TargetName="Bg" Property="Background" Value="#E8F1FF"/>
                        <Setter TargetName="Dot" Property="Visibility" Value="Visible"/>
                    </Trigger>
                </ControlTemplate.Triggers>
            </ControlTemplate>
            """;
        return (ControlTemplate)System.Windows.Markup.XamlReader.Parse(template);
    }

    /// <summary>弹窗并返回用户的选择。</summary>
    /// <param name="owner">父窗口；显示模态时用。</param>
    /// <param name="remember">输出：是否勾了「下次不再提示」。</param>
    public static CloseChoice Ask(Window owner, out bool remember)
    {
        var dlg = new CloseConfirmDialog("窗拍");

        // Owner 只能挂在「已经显示过」的窗口上，否则 WPF 直接抛
        // InvalidOperationException（诊断进程里构造但从未显示的窗口就会踩到）。
        // 挂不上时退化为无 Owner 的居中模态，交互本身不受影响。
        if (owner is { IsLoaded: true })
        {
            dlg.Owner = owner;

            // 与父窗口同尺寸 + CenterOwner ⇒ 正好覆盖首页区域，Scrim 才能把整页压暗。
            // 父窗口还没量过尺寸时保持卡片尺寸，至少不会闪一个占满屏幕的空白层。
            if (owner.ActualWidth > 0 && owner.ActualHeight > 0)
            {
                dlg.Width = owner.ActualWidth;
                dlg.Height = owner.ActualHeight;
            }
        }

        var ok = dlg.ShowDialog();

        remember = ok == true && dlg.RememberBox.IsChecked == true;
        return ok == true ? dlg._choice : CloseChoice.Cancel;
    }
}
