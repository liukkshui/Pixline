namespace Sillshot.Core.ScrollCapture;

/// <summary>
/// 拼接分支（v0.5.5，对齐 Snow Shot 的 <c>StitchBranch</c>）。
///
/// 为什么要把分支显式化：原来的实现只有一个「拼上了 / 没拼上」的布尔概念，
/// 导致「向上翻页」和「往回滚但还在画布内」这两种完全不同的情况没有各自的
/// 处理路径，只能一律报「对不上」。
///
/// Snow Shot 把滚动归纳成五态，每种有自己的画布操作：
/// <code>
/// Append     向下滚，在画布尾部追加新内容
/// Prepend    向上滚出画布顶端，在画布头部插入新内容
/// Contained  新帧完全落在已有画布内（往回滚但没超出），画布不变
/// Skip       两帧完全相同，跳过（防重复拼接）
/// NoMovement 判不出可信位移，什么都不做
/// </code>
///
/// 枚举数值与语义一一对应，不做隐式合并——这才是「一会上一会下」能拼对的前提。
/// </summary>
public enum StitchBranch
{
    /// <summary>向下滚：在画布尾部追加。</summary>
    Append = 0,

    /// <summary>向上滚出画布顶端：在画布头部插入。</summary>
    Prepend = 1,

    /// <summary>新帧完全落在已有画布内。画布不变，只移动视口。</summary>
    Contained = 2,

    /// <summary>两帧完全相同，跳过。</summary>
    Skip = 3,

    /// <summary>判不出可信位移，什么都不做。</summary>
    NoMovement = 4,
}

/// <summary>
/// 视口状态（v0.5.5，对齐 Snow Shot 的 <c>ViewportState</c>）。
///
/// `Position` 是当前视口顶端在画布上的行号。向上翻页时它可能变负——
/// 负值意味着「画布顶部还不够，需要往上长」，这就是 Prepend 的触发条件。
///
/// 为什么不直接用一个 offset 整数：Position 与 MaxPosition 是一对，
/// 后者记录「历史最大位置」，用于判断新帧是否落在已知内容内（Contained）。
/// 两个值一起才够表达三态。
/// </summary>
public readonly record struct ViewportState(long Position, long MaxPosition)
{
    /// <summary>初始状态：视口在 0，历史最大也是 0。</summary>
    public static ViewportState Empty => new(0, 0);

    /// <summary>
    /// 应用一次位移，得到新状态与该次的分支判定。
    ///
    /// Snow Shot 的语义（照抄，因为它是对的）：
    /// - offset &gt; 0 表示内容**上移**（向下翻），视口位置增加
    /// - offset &lt; 0 表示内容**下移**（向上翻），视口位置减少
    /// - 位置变负 → 需要 Prepend（画布往上长）
    /// - 位置 > MaxPosition → Append（画布往下长）
    /// - 其余 → Contained（在已知内容内移动）
    /// </summary>
    /// <param name="offset">本次位移（正=向下翻，负=向上翻）。</param>
    /// <param name="viewportExtent">视口高度（行）。</param>
    public ViewportTransition Transition(int offset, int viewportExtent)
    {
        var next = Position + offset;

        if (next < 0)
        {
            // 视口顶端跑出画布上方：画布要往上长 |next| 行
            return new ViewportTransition(
                StitchBranch.Prepend,
                Growth: (int)(-next),
                Next: new ViewportState(0, MaxPosition + (-next)));
        }

        if (next > MaxPosition)
        {
            // 视口底端跑出画布下方：画布要往下长 (next - MaxPosition) 行
            return new ViewportTransition(
                StitchBranch.Append,
                Growth: (int)(next - MaxPosition),
                Next: new ViewportState(next, next));
        }

        // 落在已有内容内，画布不变
        return new ViewportTransition(
            StitchBranch.Contained,
            Growth: 0,
            Next: new ViewportState(next, MaxPosition));
    }
}

/// <summary>一次视口转移的结果。</summary>
/// <param name="Branch">该走哪个分支。</param>
/// <param name="Growth">画布需要增长的行数（Contained 时为 0）。</param>
/// <param name="Next">转移后的状态。</param>
public readonly record struct ViewportTransition(StitchBranch Branch, int Growth, ViewportState Next);
