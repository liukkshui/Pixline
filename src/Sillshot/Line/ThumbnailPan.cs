using Sillshot.Core.Storage;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Sillshot.Core;

namespace Sillshot.Line;

// Only the brush viewport moves: the card, soft edge and label stay stationary.
internal sealed class ThumbnailPan
{
    private readonly PegThumbnail _layout;
    private readonly ImageBrush _brush;
    private readonly LinearGradientBrush? _mask;
    private readonly RectangleGeometry? _edgeClip;
    private readonly BitmapSource _restThumbnail;
    private readonly ImageAssetHandle? _asset;
    private BitmapSource? _panPreview;
    private bool _showingPanPreview;
    private double _leadReveal = 1;  // 1 = 首端圆角闭合清晰；0 = 首端开放渐隐（滑离起点时）
    private double _trailReveal;     // 0 = 尾端开放渐隐；1 = 尾端圆角闭合清晰（滑到终点时）
    private readonly DispatcherTimer _timer;
    private bool _inside, _waiting;
    private double _position, _target;
    private long _last;
    public bool IsBrowsing => _inside;
    public bool IsSpecial => _layout.IsSpecial;
    public BitmapSource Image => _restThumbnail;

    public ThumbnailPan(
        Rectangle surface,
        BitmapSource restThumbnail,
        PegThumbnail layout,
        ImageAssetHandle? asset = null)
    {
        _restThumbnail = restThumbnail;
        _asset = asset;
        _layout = layout;
        _showingPanPreview = asset is null;
        _brush = new ImageBrush(restThumbnail)
        {
            Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox
        };
        _position = _target = layout.Rest;
        if (layout.IsSpecial)
        {
            _edgeClip = new RectangleGeometry { RadiusX = 10, RadiusY = 10 };
            surface.Clip = _edgeClip;
        }
        _mask = !layout.IsSpecial ? null : new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = layout.Vertical ? new Point(0, 1) : new Point(1, 0),
            GradientStops = new GradientStopCollection
            {
                // 首端（长图上边 / 宽图左边）：index 0, 1, 2
                new(Colors.Black, 0.00),
                new(Colors.Black, 0.07),
                new(Colors.Black, 0.16),
                // 尾端（长图下边 / 宽图右边）：index 3, 4, 5, 6
                new(Colors.Black, 0.72),
                new(Colors.Black, 0.82),
                new(Colors.Black, 0.91),
                new(Colors.Black, 1.00),
            }
        };
        Render();
        surface.Fill = _brush;
        surface.OpacityMask = _mask;
        _timer = new DispatcherTimer(DispatcherPriority.Render);
        _timer.Tick += Tick;
    }

    private CancellationTokenSource? _browse, _segment;
    private int _index = -1;
    private BitmapSource? _tile;
    private double _first, _span;

    private async void EnsurePanPreview()
    {
        if (_asset == null || _browse != null) return;
        _browse = new();
        var token = _browse.Token;
        try
        {
            var loaded = await _asset.GetPanPreviewAsync(_layout.Crop, token);
            if (token.IsCancellationRequested) return;
            if (loaded == null) { ReleasePreview(); return; }
            _panPreview = loaded;
            _showingPanPreview = true;
            Render();
        }
        catch (OperationCanceledException) { }
    }

    private async void RequestSegment(int index, int count, int length)
    {
        if (index == _index || _asset == null) return;
        _index = index;
        _segment?.Cancel();
        _segment?.Dispose();
        _segment = new();
        var token = _segment.Token;
        try
        {
            // Avoid decoding every crossed tile while scrubbing rapidly.
            await System.Threading.Tasks.Task.Delay(55, token);
            var tile = await _asset.GetSegmentAsync(_layout.Vertical, index, count, token);
            if (token.IsCancellationRequested || tile == null) return;
            _tile = tile;
            _first = Math.Max(0, Math.Floor((index - .5) * length / count)) / length;
            _span = Math.Min(length, Math.Ceiling((index + 1.5) * length / count)) / length - _first;
            Render();
        }
        catch (OperationCanceledException) { }
    }

    public void ReleasePreview()
    {
        if (_asset is null) return;
        _browse?.Cancel();
        _browse?.Dispose();
        _browse = null;
        _segment?.Cancel();
        _segment?.Dispose();
        _segment = null;
        _tile = null;
        _index = -1;
        _brush.Viewbox = new Rect(0,0,1,1);
        _panPreview = null;
        _showingPanPreview = false;
        _brush.ImageSource = _restThumbnail;
    }

    public void Move(Point p)
    {
        _target = _layout.Progress(p.X,p.Y, _inside && !_waiting ? _target : null);
        if (!_inside)
        {
            _inside = _waiting = true;
            _timer.Stop();
            _timer.Interval = TimeSpan.FromMilliseconds(400);
            _timer.Start();
        }
        else if (!_waiting && !_timer.IsEnabled && _target != _position)
        {
            EnsurePanPreview();
            Animate();
        }
    }

    public void Leave()
    {
        if (!_inside) return;
        _inside = _waiting = false;
        _target = _layout.Rest;
        _timer.Stop();
        if (_position != _target || _trailReveal != 0 || _leadReveal != 1) Animate();
        else ReleasePreview();
    }

    public void Reset()
    {
        _timer.Stop();
        _inside = _waiting = false;
        _leadReveal = 1;
        _trailReveal = 0;
        _target = _position = _layout.Rest;
        ReleasePreview();
        Render();
    }

    private void Animate()
    {
        _last = Environment.TickCount64;
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Start();
    }

    private void Tick(object? sender,EventArgs args)
    {
        if (_waiting)
        {
            _waiting = false;
            _timer.Stop();
            if (_target != _position || _trailReveal != TrailEdgeTarget || _leadReveal != LeadEdgeTarget)
            {
                EnsurePanPreview();
                Animate();
            }
            return;
        }
        long now = Environment.TickCount64;
        double amount = SystemParameters.ClientAreaAnimation ? 1-Math.Exp(-(now-_last)/45.0) : 1;
        _last = now;
        _position += (_target-_position)*amount;
        if (Math.Abs(_position-_target) < .0005) _position = _target;
        // 双端渐隐与圆角独立平滑过渡：长图上/下边与宽图左/右边均无突兀跳变。
        double leadTarget = LeadEdgeTarget;
        _leadReveal += (leadTarget - _leadReveal) * amount;
        if (Math.Abs(leadTarget - _leadReveal) < .002) _leadReveal = leadTarget;

        double trailTarget = TrailEdgeTarget;
        _trailReveal += (trailTarget - _trailReveal) * amount;
        if (Math.Abs(trailTarget - _trailReveal) < .002) _trailReveal = trailTarget;

        if (_position == _target && _leadReveal == leadTarget && _trailReveal == trailTarget)
        {
            _timer.Stop();
            if (!_inside && Math.Abs(_position - _layout.Rest) < .0005)
                ReleasePreview();
        }
        Render();
    }

    private double LeadEdgeTarget => !_inside || !IsSpecial || _position <= .005 ? 1 : 0;
    private double TrailEdgeTarget => _inside && IsSpecial && _position >= .995 ? 1 : 0;

    private void Render()
    {
        if (!_showingPanPreview)
        {
            // 静态封面本身只包含可见首帧区域，直接铺满整个矩形。
            _brush.Viewbox = new Rect(0, 0, 1, 1);
        }
        else
        {
            double fraction = _layout.Fraction;
            double start = (1-fraction)*_position;
            if (_asset != null && _panPreview != null)
            {
                int length = _layout.Vertical ? _asset.PixelHeight : _asset.PixelWidth;
                int cross = _layout.Vertical ? _asset.PixelWidth : _asset.PixelHeight;
                if (length > 12L * cross)
                {
                    int count = (int)Math.Ceiling(length / (5.0 * cross));
                    RequestSegment(Math.Clamp((int)((start + fraction / 2) * count), 0, count - 1), count, length);
                }
                if (_tile != null && start >= _first && start + fraction <= _first + _span + 1e-9)
                {
                    _brush.ImageSource = _tile;
                    start = (start - _first) / _span;
                    fraction /= _span;
                }
                else _brush.ImageSource = _panPreview;
            }
            _brush.Viewbox = _layout.Vertical
                ? new Rect(0,start,1,fraction) : new Rect(start,0,fraction,1);
        }
        if (_mask == null) return;
        // 开放端将裁剪矩形往外延伸 12px，把该侧圆角完全推出绘制区外；
        // 外层 Frame 已设为无边框透明，阴影会 100% 跟随图像 Alpha 自然淡出。
        double leadExtra = 12 * (1 - _leadReveal);
        double trailExtra = 12 * (1 - _trailReveal);
        _edgeClip!.Rect = _layout.Vertical
            ? new Rect(0, -leadExtra, _layout.Width, _layout.Height + leadExtra + trailExtra)
            : new Rect(-leadExtra, 0, _layout.Width + leadExtra + trailExtra, _layout.Height);

        // 首端（长图顶边 / 宽图左边）渐隐
        SetAlpha(0, 0.00, _leadReveal);
        SetAlpha(1, 0.55, _leadReveal);
        SetAlpha(2, 1.00, _leadReveal);
        // 尾端（长图底边 / 宽图右边）渐隐
        SetAlpha(4, 0.80, _trailReveal);
        SetAlpha(5, 0.42, _trailReveal);
        SetAlpha(6, 0.00, _trailReveal);
    }

    private void SetAlpha(int index,double opacity,double reveal)
    {
        byte alpha = (byte)Math.Round(255*(opacity+(1-opacity)*reveal));
        var stop = _mask!.GradientStops[index];
        if (stop.Color.A != alpha) stop.Color = Color.FromArgb(alpha,0,0,0);
    }
}
