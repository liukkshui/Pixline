using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Sillshot.UI;

/// <summary>
/// 滑块的滚轮行为（v1.2.7）。
///
/// WPF 的 Slider 默认不响应滚轮，滚轮会被外层 ScrollViewer 吃掉去滚页面——
/// 在设置页里，光标停在滑块上滚动却让整页跳走，是很差的交互。
/// 打开这个附加属性后：滚轮按 TickFrequency（无 tick 时按量程 1/20）步进，
/// 并且把事件标记为已处理，页面不跟着滚。
/// </summary>
public static class SliderWheel
{
    public static readonly DependencyProperty EnabledProperty =
        DependencyProperty.RegisterAttached(
            "Enabled",
            typeof(bool),
            typeof(SliderWheel),
            new PropertyMetadata(false, OnEnabledChanged));

    public static void SetEnabled(DependencyObject element, bool value) =>
        element.SetValue(EnabledProperty, value);

    public static bool GetEnabled(DependencyObject element) =>
        (bool)element.GetValue(EnabledProperty);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider slider) return;

        slider.PreviewMouseWheel -= OnPreviewMouseWheel;
        if (e.NewValue is true) slider.PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not Slider slider) return;
        if (slider.Minimum >= slider.Maximum) return;

        var step = slider.TickFrequency > 0
            ? slider.TickFrequency
            : (slider.Maximum - slider.Minimum) / 20.0;

        var next = slider.Value + (e.Delta > 0 ? step : -step);

        if (slider.IsSnapToTickEnabled)
        {
            var origin = slider.Minimum;
            var snapped = origin + Math.Round((next - origin) / step) * step;
            next = snapped;
        }

        slider.Value = Math.Clamp(next, slider.Minimum, slider.Maximum);
        e.Handled = true;
    }
}
