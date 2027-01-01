using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Sillshot.UI.Apple;

// The source is a sibling, never the containing grid. Only the tab labels
// are sampled; the desktop and the history thumbnails are not read.
public sealed class FilterLens : FrameworkElement
{
    private readonly VisualBrush _source = new() { ViewboxUnits = BrushMappingMode.Absolute,
        Stretch = Stretch.Fill, AutoLayoutContent = false };
    private static readonly DependencyProperty Phase = DependencyProperty.Register(
        "Phase", typeof(double), typeof(FilterLens),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));
    private Rect _start, _target;

    private Rect At(double p)
    {
        if (p >= 1) return _target;
        double ease = 1 - Math.Pow(1-p, 3);
        double travel = _target.X - _start.X;
        double swell = Math.Sin(p*Math.PI) * Math.Min(12, Math.Abs(travel)*.14);
        double width = _start.Width + (_target.Width-_start.Width)*ease + swell;
        double center = _start.X + _start.Width/2 +
            (travel + (_target.Width-_start.Width)/2)*ease;
        double x = Math.Clamp(center-width/2, 0, Math.Max(0,ActualWidth-width));
        return new Rect(x,0,width,ActualHeight);
    }

    internal void Move(FrameworkElement labels, double x, double width, bool animate)
    {
        _source.Visual = labels;
        var current = At((double)GetValue(Phase));
        _target = new Rect(x,0,width,ActualHeight);
        _start = current;
        BeginAnimation(Phase, null);
        if (animate && current.Width > 0 && SystemParameters.ClientAreaAnimation &&
            !SystemParameters.HighContrast && RenderCapability.Tier > 0)
            BeginAnimation(Phase, new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(285))
                { FillBehavior = FillBehavior.Stop });
        InvalidateVisual();
    }

    private static LinearGradientBrush Gradient(params (double at,string color)[] stops)
    {
        var b=new LinearGradientBrush { StartPoint=new Point(.5,0),EndPoint=new Point(.5,1) };
        foreach(var (at,color) in stops)
            b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(color),at));
        b.Freeze();
        return b;
    }
    private static readonly Brush Body = Gradient((0,"#FFFFFF"),(.18,"#FAFDFF"),(.74,"#EAF3FF"),(1,"#FCFEFF"));
    private static readonly Pen Edge = new(Gradient((0,"#FFFFFF"),(.52,"#9DB8DC"),(1,"#FFFFFF")),1.1);
    private static readonly Brush Shadow = Gradient((0,"#00143F80"),(1,"#34143F80"));

    protected override void OnRender(DrawingContext dc)
    {
        if (_target.Width <= 0 || ActualHeight < 4 || _source.Visual == null) return;
        double p = (double)GetValue(Phase);
        var r=At(p);
        r.Height=ActualHeight;
        double radius=r.Height/2;
        var shadow=r;
        shadow.Offset(0,1.6);
        dc.DrawRoundedRectangle(Shadow,null,shadow,radius,radius);
        dc.DrawRoundedRectangle(Body,Edge,r,radius,radius);
        // Refract a narrow zone around the rim in motion. The type at
        // rest stays at 1:1. Each band samples the same local label row.
        double lift=Math.Sin(Math.PI*p);
        int bands=lift>.01 ? 4 : 1;
        for(int i=0;i<bands;i++)
        {
            double inset=.65+i*1.4;
            var inner=r;
            inner.Inflate(-inset,-inset);
            if(inner.IsEmpty) break;
            var sample=r;
            sample.Inflate(-lift*(.8+1.25*i),-lift*(.35+.42*i));
            if(sample.IsEmpty) break;
            _source.Viewbox=sample;
            dc.PushClip(new RectangleGeometry(inner,radius-inset,radius-inset));
            dc.DrawRectangle(Body,null,r);
            dc.DrawRectangle(_source.CloneCurrentValue(),null,r);
            dc.Pop();
        }
    }
}
