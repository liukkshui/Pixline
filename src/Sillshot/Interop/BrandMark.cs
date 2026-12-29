using System.Windows;
using System.Windows.Media;

namespace Sillshot.Interop;

public static class BrandMark
{
    public static Geometry Symbol { get; } = Build(false);
    internal static Geometry Small { get; } = Build(true);

    // A single silhouette, with transparent gaps so the clips work on any surface.
    private static Geometry Build(bool small)
    {
        var curve = Geometry.Parse("M 3,3 Q 50,30 97,3");
        var pen = new Pen(Brushes.Black, small ? 5 : 3.7)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
        };
        Geometry shape = curve.GetWidenedPathGeometry(pen);
        var clips = new GeometryGroup();
        foreach (var (x,y,angle) in new[] { (21d,12d,14d), (50d,18d,0d), (79d,12d,-14d) })
        {
            var rotation = new RotateTransform(angle,x,y);
            bool middle = angle == 0;
            double width = (middle ? 30 : 28) - (small ? 3 : 1);
            double gap = small ? 2.6 : 1.6;
            var photo = new RectangleGeometry(new Rect(x-width/2,y+5,width,middle ? 36 : 32),4,4,rotation);
            shape = Geometry.Combine(shape,photo,GeometryCombineMode.Union,null);
            var clip = new Rect(x-2.6,y-5,5.2,12);
            clips.Children.Add(new RectangleGeometry(clip,2,2,rotation));
            clip.Inflate(gap,gap);
            shape = Geometry.Combine(shape,new RectangleGeometry(clip,2+gap,2+gap,rotation),
                GeometryCombineMode.Exclude,null);
        }
        var result = Geometry.Combine(shape,clips,GeometryCombineMode.Union,null);
        result.Freeze();
        return result;
    }
}
