using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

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
/// 「关闭时要怎么做」对话框（v1.0）。
///
/// 用户要求：每一次关闭时带选择窗口，并且有「下次不再提示」。
///
/// 为什么不用 MessageBox：它只能放按钮，放不下勾选框，
/// 而且三个选项的按钮文案在这里有语义（收起/退出），不是「是/否」能表达的。
///
/// 默认选中「收起到托盘」：截图工具的常态，也是最不容易让人误丢程序的选择。
/// </summary>
public sealed class CloseConfirmDialog : Window
{
    private CloseChoice _choice = CloseChoice.Cancel;

    private CloseConfirmDialog(string appName)
    {
        Title = appName;
        Width = 420;
        Height = 236;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(0xF7, 0xF7, 0xFA));

        var root = new Grid { Margin = new Thickness(22, 20, 22, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 标题
        root.Children.Add(new TextBlock
        {
            Text = "关闭窗拍",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x34)),
        });

        // 说明
        var hint = new TextBlock
        {
            Text = "收起到托盘可以继续用热键截图；退出会停止所有功能。",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x7A, 0x7A, 0x8A)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        };
        Grid.SetRow(hint, 1);
        root.Children.Add(hint);

        // 三个选项（单选）
        var options = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var tray = MakeRadio("收起到托盘继续运行", isChecked: true);
        var exit = MakeRadio("直接退出程序", isChecked: false);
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
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x6A)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        footer.Children.Add(RememberBox);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var ok = new Button
        {
            Content = "确定", Width = 84, Height = 30, IsDefault = true,
        };
        var cancel = new Button
        {
            Content = "取消", Width = 84, Height = 30,
            Margin = new Thickness(8, 0, 0, 0), IsCancel = true,
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(buttons);

        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;

        ok.Click += (_, _) =>
        {
            _choice = tray.IsChecked == true ? CloseChoice.MinimizeToTray : CloseChoice.Exit;
            DialogResult = true;
        };
        cancel.Click += (_, _) =>
        {
            _choice = CloseChoice.Cancel;
            DialogResult = false;
        };
    }

    /// <summary>用户是否勾了「下次不再提示」。</summary>
    public bool Remember { get; private set; }

    private CheckBox RememberBox { get; }

    private static RadioButton MakeRadio(string text, bool isChecked) => new()
    {
        Content = text,
        GroupName = "CloseChoice",
        IsChecked = isChecked,
        FontSize = 13,
        Margin = new Thickness(0, 0, 0, 10),
        Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x44)),
    };

    /// <summary>
    /// 弹窗并返回用户的选择。
    /// </summary>
    /// <param name="owner">父窗口；显示模态时用。</param>
    /// <param name="remember">输出：是否勾了「下次不再提示」。</param>
    public static CloseChoice Ask(Window owner, out bool remember)
    {
        var dlg = new CloseConfirmDialog("窗拍") { Owner = owner };
        var ok = dlg.ShowDialog();

        remember = ok == true && dlg.RememberBox.IsChecked == true;
        return ok == true ? dlg._choice : CloseChoice.Cancel;
    }
}
