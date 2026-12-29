namespace Sillshot.Core.ScrollCapture;

// UIA reports travel as a percentage of the scrollable range, not of the document.
public readonly record struct ScrollPosition(string Pane, int Viewport, double ViewSize, double Percent)
{
    public int? Estimate(ScrollPosition next)
    {
        if (string.IsNullOrEmpty(Pane) || Pane != next.Pane || Viewport != next.Viewport ||
            Viewport <= 0 || ViewSize != next.ViewSize || !(ViewSize > 0 && ViewSize < 100) ||
            !(Percent >= 0 && Percent <= 100 && next.Percent >= 0 && next.Percent <= 100)) return null;
        double pixels = (next.Percent-Percent)*Viewport*(100-ViewSize)/(100*ViewSize);
        return Math.Abs(pixels) <= Viewport ? (int)Math.Round(pixels) : null;
    }
}
