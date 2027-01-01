using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Sillshot.Core;
using Sillshot.Core.Storage;

namespace Sillshot.UI;

/// <summary>
/// 主页历史记录长图 / 超宽图悬停滑动浏览控制器：
/// - 复用 PegThumbnail 的缩短光标行程算法（不要求鼠标移到最边缘就能看到末尾）；
/// - 悬停 300ms 后才激活，避免快速掠过误触发；
/// - 到达末尾后渐隐自然消失；鼠标移出平滑回弹到起始位置；
/// - 绝不解码完整超长原图（复用 ImageAssetHandle.GetPanPreviewAsync）；
/// - 仅移动 ImageBrush.Viewbox，卡片操作按钮、时间胶囊与布局尺寸完全静止。
/// </summary>
internal sealed class HomeImagePanController : IDisposable
{
    private const int HoverActivationDelayMs = 300;

    private readonly Border _host;
    private readonly ImageBrush _brush;
    private readonly LinearGradientBrush _mask;
    private readonly PegThumbnail _layout;
    private readonly BitmapSource _restThumb;
    private readonly ImageAssetHandle? _asset;
    private readonly DispatcherTimer _timer;

    private BitmapSource? _panPreview;
    private CancellationTokenSource? _panCts;
    private bool _showingPan;
    private bool _inside;
    private bool _waiting;
    private bool _paused;
    private double _position;
    private double _target;
    private double _trailFade = 1.0; // 1 = 尾端渐隐激活；0 = 到达末尾渐隐自然消失
    private long _lastTick;
    private bool _disposed;

    public HomeImagePanController(
        Border host,
        BitmapSource restThumb,
        PegThumbnail layout,
        ImageAssetHandle? asset)
    {
        _host = host;
        _restThumb = restThumb;
        _layout = layout;
        _asset = asset;
        _showingPan = asset is null;
        _position = _target = layout.Rest;

        _brush = new ImageBrush(restThumb)
        {
            Stretch = Stretch.UniformToFill,
            ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
        };
        _mask = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = layout.Vertical ? new Point(0, 1) : new Point(1, 0),
            GradientStops = new GradientStopCollection
            {
                new(Colors.Black, 0.00),
                new(Colors.Black, 0.72),
                new(Color.FromArgb(0xB4, 0, 0, 0), 0.87),
                new(Color.FromArgb(0x1C, 0, 0, 0), 1.00),
            }
        };

        _host.Background = _brush;
        _host.OpacityMask = _mask;
        RenderOptions.SetBitmapScalingMode(_host, BitmapScalingMode.HighQuality);

        _timer = new DispatcherTimer(DispatcherPriority.Render);
        _timer.Tick += OnTick;
        Render();
    }

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        if (paused) Leave();
    }

    public void Move(Point ptInHost)
    {
        if (_disposed || _paused) return;
        _target = _layout.Progress(ptInHost.X, ptInHost.Y, _inside && !_waiting ? _target : null);
        if (!_inside)
        {
            _inside = true;
            _waiting = true;
            _timer.Stop();
            _timer.Interval = TimeSpan.FromMilliseconds(HoverActivationDelayMs);
            _timer.Start();
        }
        else if (!_waiting && !_timer.IsEnabled && Math.Abs(_target - _position) > 0.001)
        {
            EnsurePanPreview();
            StartAnimating();
        }
    }

    public void Leave()
    {
        if (!_inside) return;
        _inside = false;
        _waiting = false;
        _target = _layout.Rest;
        _timer.Stop();
        if (Math.Abs(_position - _target) > 0.001 || Math.Abs(_trailFade - 1.0) > 0.01)
            StartAnimating();
        else
            ReleasePanPreview();
    }

    private void StartAnimating()
    {
        _lastTick = Environment.TickCount64;
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Start();
    }

    private async void EnsurePanPreview()
    {
        if (_asset is null || _panCts is not null || _disposed) return;
        _panCts = new CancellationTokenSource();
        var token = _panCts.Token;
        try
        {
            var loaded = await _asset.GetPanPreviewAsync(_layout.Crop, token);
            if (token.IsCancellationRequested || _disposed) return;
            if (loaded is null) return;
            _panPreview = loaded;
            _showingPan = true;
            Render();
        }
        catch (OperationCanceledException) { }
    }

    private void ReleasePanPreview()
    {
        _panCts?.Cancel();
        _panCts?.Dispose();
        _panCts = null;
        _panPreview = null;
        _showingPan = _asset is null;
        _brush.ImageSource = _restThumb;
        _brush.Viewbox = new Rect(0, 0, 1, 1);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed) { _timer.Stop(); return; }
        if (_waiting)
        {
            _waiting = false;
            _timer.Stop();
            EnsurePanPreview();
            StartAnimating();
            return;
        }

        var now = Environment.TickCount64;
        var k = SystemParameters.ClientAreaAnimation ? 1.0 - Math.Exp(-(now - _lastTick) / 48.0) : 1.0;
        _lastTick = now;

        _position += (_target - _position) * k;
        if (Math.Abs(_position - _target) < 0.0008) _position = _target;

        var fadeTarget = _inside && _position >= 0.985 ? 0.0 : 1.0;
        _trailFade += (fadeTarget - _trailFade) * k;
        if (Math.Abs(_trailFade - fadeTarget) < 0.005) _trailFade = fadeTarget;

        Render();

        if (Math.Abs(_position - _target) < 0.0008 && Math.Abs(_trailFade - fadeTarget) < 0.005)
        {
            _timer.Stop();
            if (!_inside && Math.Abs(_position - _layout.Rest) < 0.001)
                ReleasePanPreview();
        }
    }

    private void Render()
    {
        if (!_showingPan)
        {
            _brush.ImageSource = _restThumb;
            _brush.Viewbox = new Rect(0, 0, 1, 1);
        }
        else
        {
            if (_panPreview is not null) _brush.ImageSource = _panPreview;
            var frac = Math.Clamp(_layout.Fraction, 0.05, 1.0);
            var start = (1.0 - frac) * _position;
            _brush.Viewbox = _layout.Vertical
                ? new Rect(0, start, 1, frac)
                : new Rect(start, 0, frac, 1);
        }

        // 到达末尾后渐隐自然消失（Alpha 趋近 255）；离开末尾时恢复柔和渐隐。
        var aMid = (byte)Math.Round(255 - (255 - 0xB4) * _trailFade);
        var aEnd = (byte)Math.Round(255 - (255 - 0x1C) * _trailFade);
        _mask.GradientStops[2].Color = Color.FromArgb(aMid, 0, 0, 0);
        _mask.GradientStops[3].Color = Color.FromArgb(aEnd, 0, 0, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        ReleasePanPreview();
    }
}

/// <summary>
/// 主页溢出便笺悬停浏览控制器（300ms 延迟激活，仅平移文字内容 RenderTransform，不重排布局）。
/// </summary>
internal sealed class HomeNotePanController : IDisposable
{
    private const int HoverActivationDelayMs = 300;
    private readonly FrameworkElement _textHost;
    private readonly TranslateTransform _shift = new();
    private readonly DispatcherTimer _timer;
    private double _overflowHeight;
    private bool _inside;
    private bool _waiting;
    private bool _paused;
    private double _currentY;
    private double _targetY;
    private long _lastTick;
    private bool _disposed;

    public HomeNotePanController(FrameworkElement textHost, double overflowHeight)
    {
        _textHost = textHost;
        _overflowHeight = Math.Max(0, overflowHeight);
        _textHost.RenderTransform = _shift;
        _timer = new DispatcherTimer(DispatcherPriority.Render);
        _timer.Tick += OnTick;
    }

    public void SetOverflow(double overflowHeight) => _overflowHeight = Math.Max(0, overflowHeight);

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        if (paused) Leave();
    }

    public void Move(double normalizedY)
    {
        if (_disposed || _paused || _overflowHeight <= 4) return;
        // 缩短行程：[0.15..0.85] 映射到 [0..1]
        var u = Math.Clamp((normalizedY - 0.15) / 0.70, 0.0, 1.0);
        _targetY = -u * _overflowHeight;
        if (!_inside)
        {
            _inside = true;
            _waiting = true;
            _timer.Stop();
            _timer.Interval = TimeSpan.FromMilliseconds(HoverActivationDelayMs);
            _timer.Start();
        }
        else if (!_waiting && !_timer.IsEnabled && Math.Abs(_targetY - _currentY) > 0.5)
        {
            StartAnimating();
        }
    }

    public void Leave()
    {
        if (!_inside) return;
        _inside = false;
        _waiting = false;
        _targetY = 0;
        _timer.Stop();
        if (Math.Abs(_currentY) > 0.5) StartAnimating();
    }

    private void StartAnimating()
    {
        _lastTick = Environment.TickCount64;
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Start();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed) { _timer.Stop(); return; }
        if (_waiting)
        {
            _waiting = false;
            _timer.Stop();
            StartAnimating();
            return;
        }
        var now = Environment.TickCount64;
        var k = SystemParameters.ClientAreaAnimation ? 1.0 - Math.Exp(-(now - _lastTick) / 48.0) : 1.0;
        _lastTick = now;
        _currentY += (_targetY - _currentY) * k;
        if (Math.Abs(_currentY - _targetY) < 0.4)
        {
            _currentY = _targetY;
            _timer.Stop();
        }
        _shift.Y = _currentY;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
    }
}
