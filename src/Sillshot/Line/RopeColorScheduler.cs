using System.Windows.Threading;
using Microsoft.Win32;
using Sillshot.Core;
using Sillshot.Diagnostics;

namespace Sillshot.Line;

/// <summary>
/// 全进程共享的多显示器绳索自动颜色调度器（由 ScreenManager 统一拥有与释放）。
/// 职责：
/// 1. 每台显示器独立维护 <see cref="RopeAdaptiveState"/>，绝不共用全局颜色；
/// 2. 复用单一 <see cref="RopeBackgroundSampler"/> 与单个低频 <see cref="DispatcherTimer"/>；
/// 3. 自适应节流：活跃平稳 750ms、背景突变短暂提速至 200ms、长时无变化降至 1000ms、
///    全部晾衣绳隐藏或手动模式时完全停止定时器（0 CPU、0 采样）；
/// 4. 拖拽/排序/叠放/图集展开期间冻结该屏采样；支持睡眠唤醒与显示器插拔清理。
/// </summary>
internal sealed class RopeColorScheduler : IDisposable
{
    private const int RapidIntervalMs = 200;
    private const int NormalIntervalMs = 750;
    private const int IdleIntervalMs = 1000;
    private const long RapidWindowMs = 1400;
    private const long IdleAfterMs = 6000;

    private readonly Dispatcher _dispatcher;
    private readonly Func<IReadOnlyList<LineWindow>> _linesProvider;
    private readonly RopeBackgroundSampler _sampler = new();
    private readonly Dictionary<string, RopeAdaptiveState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _timer;

    private bool _disposed;
    private bool _suspendedByPower;
    private bool _inTick;
    private long _rapidUntilMs;
    private long _lastChangeMs;
    private int _currentIntervalMs = NormalIntervalMs;

    public RopeColorScheduler(Dispatcher dispatcher, Func<IReadOnlyList<LineWindow>> linesProvider)
    {
        _dispatcher = dispatcher;
        _linesProvider = linesProvider;
        _lastChangeMs = Environment.TickCount64;
        _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(NormalIntervalMs)
        };
        _timer.Tick += OnTick;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    /// <summary>同步显示器拓扑：清理已断开显示器的独立状态，避免内存残留。</summary>
    public void SyncDevices(IEnumerable<string> activeDeviceNames)
    {
        if (_disposed) return;
        var active = new HashSet<string>(activeDeviceNames, StringComparer.OrdinalIgnoreCase);
        var toRemove = new List<string>();
        foreach (var key in _states.Keys)
        {
            if (!active.Contains(key)) toRemove.Add(key);
        }
        foreach (var key in toRemove) _states.Remove(key);
        EvaluateSchedule();
    }

    /// <summary>
    /// 晾衣绳展开前执行一次即时首帧采样，避免展开瞬间闪现过期颜色，并立刻激活调度器。
    /// </summary>
    public RopeColorStyle SampleImmediateForLine(LineWindow line)
    {
        if (_disposed) return RopeColorStyle.DarkOnLightPreset;

        var state = GetOrCreateState(line.DeviceName);
        var now = Environment.TickCount64;
        var darkDefault = RopeBackgroundSampler.IsSystemDarkTheme();

        if (TrySampleLine(line, out var frame))
        {
            var update = state.Update(frame, now, immediate: !state.IsInitialized);
            if (update.ShouldUpdateVisual || update.IsRapidChange)
            {
                _lastChangeMs = now;
            }
            EvaluateSchedule();
            return update.Style;
        }

        var fallback = state.RecordFailure(darkDefault);
        EvaluateSchedule();
        return fallback.Style;
    }

    /// <summary>当任一晾衣绳展开、收起、切换模式或结束拖拽冻结时调用，按需启停定时器。</summary>
    public void NotifyActivityChanged()
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(EvaluateSchedule));
            return;
        }
        EvaluateSchedule();
    }

    private bool TrySampleLine(LineWindow line, out RopeSampleFrame frame)
    {
        Span<(int StartX, int EndX)> ranges = stackalloc (int, int)[64];
        int count = line.GetClipExclusions(ranges);
        return _sampler.TrySampleStrip(line.Geometry, line.EffectiveRopeBaseY, out frame, ranges[..count]);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || _suspendedByPower || _inTick) return;
        _inTick = true;
        try
        {
            var lines = _linesProvider();
            var now = Environment.TickCount64;
            var anyEligible = false;
            var anyRapidOrChanged = false;
            var darkDefault = RopeBackgroundSampler.IsSystemDarkTheme();

            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (!line.IsAutoColorEligible) continue;
                anyEligible = true;

                var state = GetOrCreateState(line.DeviceName);
                var frozen = line.IsColorSamplingFrozen;
                state.SetFrozen(frozen);
                if (frozen) continue;

                if (TrySampleLine(line, out var frame))
                {
                    var update = state.Update(frame, now, immediate: false);
                    if (update.IsRapidChange) anyRapidOrChanged = true;
                    if (update.ShouldUpdateVisual)
                    {
                        anyRapidOrChanged = true;
                        line.ApplyAdaptiveRopeStyle(update.Style, animate: true);
                    }
                }
                else
                {
                    var fallback = state.RecordFailure(darkDefault);
                    if (fallback.ShouldUpdateVisual)
                    {
                        line.ApplyAdaptiveRopeStyle(fallback.Style, animate: true);
                    }
                }
            }

            if (!anyEligible)
            {
                StopTimer();
                return;
            }

            if (anyRapidOrChanged)
            {
                _lastChangeMs = now;
                _rapidUntilMs = now + RapidWindowMs;
            }

            AdjustInterval(now);
        }
        catch (Exception ex)
        {
            Log.Debug($"绳索自动颜色调度异常：{ex.Message}");
        }
        finally
        {
            _inTick = false;
        }
    }

    private void EvaluateSchedule()
    {
        if (_disposed || _suspendedByPower)
        {
            StopTimer();
            return;
        }

        var lines = _linesProvider();
        var anyEligible = false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].IsAutoColorEligible)
            {
                anyEligible = true;
                break;
            }
        }

        if (!anyEligible)
        {
            StopTimer();
            return;
        }

        AdjustInterval(Environment.TickCount64);
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    private void AdjustInterval(long now)
    {
        var targetMs = now < _rapidUntilMs
            ? RapidIntervalMs
            : (now - _lastChangeMs > IdleAfterMs ? IdleIntervalMs : NormalIntervalMs);

        if (_currentIntervalMs != targetMs)
        {
            _currentIntervalMs = targetMs;
            _timer.Interval = TimeSpan.FromMilliseconds(targetMs);
        }
    }

    private void StopTimer()
    {
        if (_timer.IsEnabled) _timer.Stop();
    }

    private RopeAdaptiveState GetOrCreateState(string deviceName)
    {
        var key = string.IsNullOrEmpty(deviceName) ? "__default__" : deviceName;
        if (!_states.TryGetValue(key, out var state))
        {
            state = new RopeAdaptiveState(RopeBackgroundSampler.IsSystemDarkTheme());
            _states[key] = state;
        }
        return state;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (_disposed) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_disposed) return;
            if (e.Mode == PowerModes.Suspend)
            {
                _suspendedByPower = true;
                StopTimer();
                foreach (var state in _states.Values) state.ResetTransientState();
            }
            else if (e.Mode == PowerModes.Resume)
            {
                _suspendedByPower = false;
                foreach (var state in _states.Values) state.ResetTransientState();
                _lastChangeMs = Environment.TickCount64;
                _rapidUntilMs = _lastChangeMs + RapidWindowMs;
                EvaluateSchedule();
            }
        }));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _states.Clear();
        _sampler.Dispose();
    }
}
