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
    private double _reveal;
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
            StartPoint = new Point(0,0),
            EndPoint = layout.Vertical ? new Point(0,1) : new Point(1,0),
            GradientStops = new GradientStopCollection
            {
                new(Colors.Black,0),new(Colors.Black,.70),
                new(Colors.Black,.80),new(Colors.Black,.90),new(Colors.Black,1)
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
        if (_position != _target || _reveal != 0) Animate();
        else ReleasePreview();
    }

    public void Reset()
    {
        _timer.Stop();
        _inside = _waiting = false;
        _reveal = 0;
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
            if (_target != _position || _reveal != EdgeTarget)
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
        // Ease the edge independently so leaving the end does not snap it open.
        double edge = EdgeTarget;
        _reveal += (edge-_reveal)*amount;
        if (Math.Abs(edge-_reveal) < .002) _reveal = edge;
        if (_position == _target && _reveal == edge)
        {
            _timer.Stop();
            if (!_inside && Math.Abs(_position - _layout.Rest) < .0005)
                ReleasePreview();
        }
        Render();
    }

    private double EdgeTarget => _inside && IsSpecial && _position >= .995 ? 1 : 0;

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
        // Extend only the trailing corners outside the painted rectangle.
        // The transparent frame lets its shadow follow the image alpha.
        double extra = 10 * (1-_reveal);
        _edgeClip!.Rect = new Rect(0,0,
            _layout.Width + (_layout.Vertical ? 0 : extra),
            _layout.Height + (_layout.Vertical ? extra : 0));
        SetAlpha(2,.85,_reveal);
        SetAlpha(3,.50,_reveal);
        SetAlpha(4,0,_reveal);
    }

    private void SetAlpha(int index,double opacity,double reveal)
    {
        byte alpha = (byte)Math.Round(255*(opacity+(1-opacity)*reveal));
        var stop = _mask!.GradientStops[index];
        if (stop.Color.A != alpha) stop.Color = Color.FromArgb(alpha,0,0,0);
    }
}
