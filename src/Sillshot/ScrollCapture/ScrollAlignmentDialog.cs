using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sillshot.ScrollCapture;

internal static class ScrollAlignmentDialog
{
    internal static int? Choose(byte[] reference, byte[] next, int width, int height, int direction)
    {
        var window = new Window
        {
            Title = "窗拍 · 手动对齐", Width = 680, Height = 640, MinWidth = 340, MinHeight = 300,
            Topmost = true, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = SystemColors.WindowBrush, Foreground = SystemColors.WindowTextBrush
        };
        var root = new DockPanel { Margin = new Thickness(16) };
        window.Content = root;
        var controls = new StackPanel { Margin = new Thickness(0,12,0,0) };
        DockPanel.SetDock(controls,Dock.Bottom);
        root.Children.Add(controls);
        var label = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var slider = new Slider { Minimum = 1-height, Maximum = height-1, TickFrequency = 1,
            IsSnapToTickEnabled = true, SmallChange = 1, LargeChange = 10, Value = direction*(height/3),
            Margin = new Thickness(0,10,0,10) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", IsCancel = true, Width = 80, Height = 32 };
        var accept = new Button { Content = "确认拼接", IsDefault = true, Width = 100, Height = 32, Margin = new Thickness(10,0,0,0) };
        accept.Click += (_,_) => window.DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(accept);
        controls.Children.Add(label); controls.Children.Add(slider); controls.Children.Add(buttons);

        // Preview the same midpoint cut as AppendConfirmed, without touching the canvas.
        BitmapSource Source(byte[] p) => BitmapSource.Create(width,height,96,96,PixelFormats.Bgr32,null,p,width*4);
        var oldImage = new Image { Source = Source(reference), Width = width, Height = height };
        var newImage = new Image { Source = Source(next), Width = width, Height = height };
        var canvas = new Canvas { Width = width, ClipToBounds = true };
        canvas.Children.Add(oldImage); canvas.Children.Add(newImage);
        root.Children.Add(new Viewbox { Child = canvas, Stretch = Stretch.Uniform });
        void Update()
        {
            int dy = (int)slider.Value, distance = Math.Abs(dy), cut = (height+distance)/2;
            canvas.Height = height+distance;
            var upper = dy < 0 ? newImage : oldImage;
            var lower = dy < 0 ? oldImage : newImage;
            Canvas.SetTop(upper,0); Canvas.SetTop(lower,distance);
            upper.Clip = new RectangleGeometry(new Rect(0,0,width,cut));
            lower.Clip = new RectangleGeometry(new Rect(0,cut-distance,width,height+distance-cut));
            accept.IsEnabled = dy != 0;
            label.Text = $"位移 {dy:+0;-0;0} px   ·   重叠 {height-distance} px   ·   向左上滚，向右下滚，方向键微调 1 px";
        }
        slider.ValueChanged += (_,_) => Update();
        window.Loaded += (_,_) => slider.Focus();
        Update();
        return window.ShowDialog() == true ? (int)slider.Value : null;
    }
}
