using System.Windows.Automation;
using Sillshot.Core.ScrollCapture;

namespace Sillshot.ScrollCapture;

internal sealed class ScrollPositionReader(int x, int y, System.Windows.Rect selection)
{
    // Never queue more work behind a hung cross-process provider.
    private static int _busy;
    private bool _disabled;

    public async Task<ScrollPosition?> ReadAsync()
    {
        if (_disabled || Interlocked.Exchange(ref _busy,1) != 0) return null;
        var task = Task.Run(() =>
        {
            try { return Read(); }
            catch (Exception) { return (ScrollPosition?)null; }
            finally { Volatile.Write(ref _busy,0); }
        });
        if (await Task.WhenAny(task,Task.Delay(140)) == task)
        {
            var value = await task;
            if (value.HasValue) return value;
        }
        _disabled = true;
        return null;
    }

    private ScrollPosition? Read()
    {
        var node = AutomationElement.FromPoint(new System.Windows.Point(x,y));
        for (int depth = 0; depth < 16 && node != null; depth++, node = TreeWalker.RawViewWalker.GetParent(node))
        {
            if (!node.TryGetCurrentPattern(ScrollPattern.Pattern,out var pattern)) continue;
            var info = ((ScrollPattern)pattern).Current;
            if (!info.VerticallyScrollable) continue;
            var rect = node.Current.BoundingRectangle;
            if (!rect.Contains(selection) || node.Current.ProcessId == Environment.ProcessId) return null;
            var id = node.GetRuntimeId();
            if (id == null || id.Length == 0) return null;
            var position = new ScrollPosition($"{node.Current.ProcessId}:{string.Join(".",id)}:{rect}",
                checked((int)Math.Round(rect.Height)),info.VerticalViewSize,info.VerticalScrollPercent);
            return position.Estimate(position) == 0 ? position : null;
        }
        return null;
    }
}
