namespace Sillshot.Core;

public sealed class DisplayRecovery
{
    public bool Locked { get; private set; }
    public bool Sleeping { get; private set; }
    public bool Disconnected { get; private set; }
    public bool Blocked => Locked || Sleeping || Disconnected;
    public long Generation { get; private set; }

    public bool Transition(bool? locked = null, bool? sleeping = null, bool? disconnected = null)
    {
        var before = Blocked;
        Disconnected = disconnected ?? Disconnected;
        Locked = locked ?? Locked;
        Sleeping = sleeping ?? Sleeping;
        if (before == Blocked) return false;
        Generation++;
        return true;
    }

    public static int RetryMs(int failure) => failure switch
    {
        1 => 300, 2 => 600, 3 => 1200, 4 => 2400, _ => 0
    };

    public static bool Valid(PixelRect bounds, PixelRect work, double scale) =>
        bounds.Width > 0 && bounds.Height > 0 && work.Width > 0 && work.Height > 0 &&
        bounds.Contains(work) && double.IsFinite(scale) && scale > 0;

    public static bool Fits(PixelRect monitor, PixelRect capture) =>
        capture.Width > 0 && capture.Height > 0 && monitor.Contains(capture);

    public static PixelRect Constrain(PixelRect rect, PixelRect work)
    {
        if (work.Width <= 0 || work.Height <= 0) return rect;
        int w = Math.Clamp(rect.Width, 1, work.Width);
        int h = Math.Clamp(rect.Height, 1, work.Height);
        return new PixelRect(Math.Clamp(rect.Left, work.Left, work.Right-w),
            Math.Clamp(rect.Top, work.Top, work.Bottom-h), w, h);
    }
}
