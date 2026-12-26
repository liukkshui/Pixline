using System.Windows;
using System.Windows.Media;
using Sillshot.UI.Apple;

namespace Sillshot.UI;

/// <summary>
/// 视觉令牌的代码侧取值口（v1.2.4）。
/// code-behind 动态建卡/建行时颜色不再写裸值，统一从这里取；
/// 键是 Theme.xaml 资源名，找不到时抛异常——令牌缺失应该在开发期暴露。
/// </summary>
public static class Tokens
{
    private static T Get<T>(string key) where T : class =>
        Application.Current.TryFindResource(key) as T
            ?? throw new InvalidOperationException($"设计令牌缺失：{key}");

    public static Brush Accent => Get<SolidColorBrush>("AccentBrush");
    public static Brush TextPrimary => Get<SolidColorBrush>("TextPrimaryBrush");
    public static Brush TextSecondary => Get<SolidColorBrush>("TextSecondaryBrush");
    public static Brush TextTertiary => Get<SolidColorBrush>("TextTertiaryBrush");
    public static Brush SurfaceCard => Get<SolidColorBrush>("SurfaceCardBrush");
    public static Brush SurfaceInset => Get<SolidColorBrush>("SurfaceInsetBrush");
    public static Brush SurfaceHover => Get<SolidColorBrush>("SurfaceHoverBrush");
    public static Brush Separator => Get<SolidColorBrush>("SeparatorBrush");
    public static Brush Danger => Get<SolidColorBrush>("DangerBrush");

    public static Style CardStyle => (Style)Get<Style>("AppleCard");
    public static Style GhostButtonStyle => (Style)Get<Style>("AppleGhostButton");
    public static Style PrimaryButtonStyle => (Style)Get<Style>("AppleButton");
    public static Style SecondaryButtonStyle => (Style)Get<Style>("AppleSecondaryButton");
    public static Style TextFieldStyle => (Style)Get<Style>("AppleTextField");

    /// <summary>卡片渐进入场（stagger）：i 为序号，超出上限后不再错开。</summary>
    public static void StaggerIn(UIElement el, int index) =>
        Motion.FadeSlideIn(el, Motion.StaggerItem,
            beginAt: TimeSpan.FromMilliseconds(Math.Min(index, Motion.StaggerMaxItems) * Motion.StaggerStep.TotalMilliseconds));

    /// <summary>页面底色（编辑对话框等窗口用）。</summary>
    public static Brush Page => Get<SolidColorBrush>("SurfacePageBrush");

    /// <summary>从十六进制建 Color（局部一次性色值用，主体颜色必须走令牌）。</summary>
    public static Color Rgb(int r, int g, int b) => Color.FromRgb((byte)r, (byte)g, (byte)b);
}
