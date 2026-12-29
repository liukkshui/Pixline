namespace Sillshot.Core;

public enum PegCrop { None, Tall, Wide, Vertical, Horizontal }

public readonly record struct PegThumbnail(PegCrop Crop, double Width, double Height, double Fraction)
{
    public static PegThumbnail Fit(int w,int h,double maxWidth,double maxHeight)
    {
        if (w <= 0 || h <= 0) throw new ArgumentOutOfRangeException();
        double width = Math.Min(maxWidth,maxHeight*16/9);
        double height = width*9/16;
        if (9L*w == 16L*h) return new(PegCrop.None,width,height,1);
        if (9L*w < 16L*h)
            return new(h > 2L*w ? PegCrop.Tall : PegCrop.Vertical,width,height,9.0*w/(16.0*h));
        return new(w > 3L*h ? PegCrop.Wide : PegCrop.Horizontal,width,height,16.0*h/(9.0*w));
    }

    public bool IsSpecial => Crop is PegCrop.Tall or PegCrop.Wide;
    public bool Vertical => Crop is PegCrop.Tall or PegCrop.Vertical;
    public double Rest => Crop is PegCrop.Vertical or PegCrop.Horizontal ? .5 : 0;

    public double Progress(double x,double y,double? previous = null)
    {
        if (Crop == PegCrop.None) return 0;
        double t = Vertical ? y/Height : x/Width;
        if (!IsSpecial) return Math.Clamp((t-.08)/.84,0,1);

        // Mirror the two ends. Keep the middle linear; taper speed continuously
        // to zero over the last 10% before each endpoint.
        double edge = Math.Min(t,1-t);
        if (edge <= .20 + 1e-12 || (edge <= .22 && previous == (t < .5 ? 0d : 1d)))
            return t < .5 ? 0 : 1;

        double d = edge - .20;
        double value = d < .10 ? d*d/.10 : (d-.05)*2;
        return t < .5 ? value : 1-value;
    }
}
