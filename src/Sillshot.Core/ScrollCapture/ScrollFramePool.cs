namespace Sillshot.Core.ScrollCapture;

/// <summary>
/// 单次长截图会话私有的有界帧缓冲池。
///
/// 设计约束：
/// - 仅复用与当前视口字节数精确一致的帧数组，避免长度不匹配导致越界或脏尾数据；
/// - 严格限制保留槽位数（默认最多 4 块），避免超大数组长期常驻内存；
/// - 内置引用去重，防止同一数组被重复归还；
/// - 会话结束/取消/异常时调用 Dispose() 立即清空全部引用，杜绝跨会话像素残留。
/// </summary>
public sealed class ScrollFramePool : IDisposable
{
    private readonly int _frameBytes;
    private readonly byte[]?[] _slots;
    private readonly object _gate = new();
    private int _count;
    private bool _disposed;

    public int FrameBytes => _frameBytes;
    public int MaxRetained => _slots.Length;
    public int RetainedCount
    {
        get
        {
            lock (_gate) return _count;
        }
    }

    public int RentHits { get; private set; }
    public int RentMisses { get; private set; }
    public int DuplicateReturnsIgnored { get; private set; }

    public ScrollFramePool(int frameBytes, int maxRetained = 4)
    {
        if (frameBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(frameBytes));
        if (maxRetained < 1 || maxRetained > 8)
            throw new ArgumentOutOfRangeException(nameof(maxRetained));

        _frameBytes = frameBytes;
        _slots = new byte[maxRetained][];
    }

    /// <summary>借出一块精确长度为 FrameBytes 的缓冲区。</summary>
    public byte[] Rent()
    {
        lock (_gate)
        {
            if (!_disposed && _count > 0)
            {
                int idx = --_count;
                var buf = _slots[idx]!;
                _slots[idx] = null;
                RentHits++;
                return buf;
            }
            RentMisses++;
        }

        return GC.AllocateUninitializedArray<byte>(_frameBytes);
    }

    /// <summary>
    /// 归还不再被任何对象（引擎、撤销栈、预览、桥接队列）引用的缓冲区。
    /// 已释放、尺寸不符、重复归还或超出容量上限时安全忽略。
    /// </summary>
    public bool Return(byte[]? buffer)
    {
        if (buffer == null || buffer.Length != _frameBytes)
            return false;

        lock (_gate)
        {
            if (_disposed)
                return false;

            for (int i = 0; i < _count; i++)
            {
                if (ReferenceEquals(_slots[i], buffer))
                {
                    DuplicateReturnsIgnored++;
                    return false;
                }
            }

            if (_count >= _slots.Length)
                return false;

            _slots[_count++] = buffer;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Array.Clear(_slots, 0, _slots.Length);
            _count = 0;
        }
    }
}
