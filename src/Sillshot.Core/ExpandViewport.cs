namespace Sillshot.Core;

/// <summary>
/// 叠放组纵向视口的纯逻辑（v1.2.5）：展开后一次最多看到 <see cref="VisibleCount"/> 张
/// （2..6，设置项），超出部分沿纵向翻页。复用 <see cref="ViewportPage"/> 的边界语义，
/// 独立成类以便与横向视口互不干扰、单独测试。
/// </summary>
public sealed class ExpandViewport
{
    private int _length;
    private int _offset;

    public ExpandViewport(int visibleCount) => VisibleCount = visibleCount;

    /// <summary>纵向同时可见上限（2..6，来自设置 StackExpandVisibleMax）。</summary>
    public int VisibleCount { get; set; }

    /// <summary>组内成员总数。</summary>
    public int Length => _length;

    /// <summary>纵向可见窗口首下标（0 起，任何操作后保持合法）。</summary>
    public int Offset => _offset;

    /// <summary>当前窗口实际显示张数。</summary>
    public int Count => Math.Clamp(_length - _offset, 0, VisibleCount);

    /// <summary>窗口外还有多少张（= 预览牌上的 +N）。</summary>
    public int HiddenBelow => Math.Max(0, _length - _offset - Count);

    /// <summary>窗口上方还有多少张（offset > 0 时可往上翻）。</summary>
    public int HiddenAbove => _offset;

    /// <summary>设成员总数；offset 自动 clamp。</summary>
    public void SetLength(int length)
    {
        _length = Math.Max(0, length);
        _offset = ClampOffset(_offset);
    }

    /// <summary>偏移移 delta 步（可负），返回 clamp 后是否真的动了。</summary>
    public bool ScrollBy(int delta)
    {
        var before = _offset;
        _offset = ClampOffset(_offset + delta);
        return _offset != before;
    }

    /// <summary>重置到顶部（收起/重展开时调）。</summary>
    public void Reset() => _offset = 0;

    private int ClampOffset(int offset)
    {
        if (_length <= 0) return 0;
        var maxStart = Math.Max(0, _length - VisibleCount);
        return Math.Clamp(offset, 0, maxStart);
    }
}
