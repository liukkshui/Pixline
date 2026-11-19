using Sillshot.Core.ScrollCapture;
using Xunit;

/// <summary>
/// 五态状态机与视口状态（v0.5.5，对齐 Snow Shot 的 StitchBranch / ViewportState）。
///
/// 这是「一会上一会下」能拼对的地基：每种滚动情形要有各自的画布操作，
/// 不能只有一个「拼上了 / 没拼上」的布尔。
/// </summary>
public class StitchBranchTests
{
    private const int ViewportH = 100;

    // ---------- 初始状态 ----------

    [Fact]
    public void 初始状态位置与最大位置都是零()
    {
        var s = ViewportState.Empty;

        Assert.Equal(0, s.Position);
        Assert.Equal(0, s.MaxPosition);
    }

    // ---------- Append（向下翻）----------

    [Fact]
    public void 向下翻超出底部时走Append()
    {
        var s = ViewportState.Empty;

        // 向下翻 40 行：位置 0 → 40，超过 MaxPosition(0)
        var t = s.Transition(offset: 40, ViewportH);

        Assert.Equal(StitchBranch.Append, t.Branch);
        Assert.Equal(40, t.Growth);       // 画布往下长 40 行
        Assert.Equal(40, t.Next.Position);
        Assert.Equal(40, t.Next.MaxPosition);
    }

    [Fact]
    public void 连续向下翻每次都在底部增长()
    {
        var s = ViewportState.Empty;

        s = s.Transition(40, ViewportH).Next;
        assertState(s, 40, 40);

        s = s.Transition(30, ViewportH).Next;
        assertState(s, 70, 70);

        var t = s.Transition(25, ViewportH);
        Assert.Equal(StitchBranch.Append, t.Branch);
        Assert.Equal(25, t.Growth);
    }

    // ---------- Prepend（向上翻出画布顶端）----------

    [Fact]
    public void 向上翻出画布顶端时走Prepend()
    {
        // 当前位置 20，往上翻 50 → 位置 -30，说明顶部还缺 30 行
        var s = new ViewportState(Position: 20, MaxPosition: 20);

        var t = s.Transition(offset: -50, ViewportH);

        Assert.Equal(StitchBranch.Prepend, t.Branch);
        Assert.Equal(30, t.Growth);        // 画布往上长 30 行
        Assert.Equal(0, t.Next.Position);  // 视口回到 0
        Assert.Equal(50, t.Next.MaxPosition); // 历史最大 +30
    }

    [Fact]
    public void 向上翻但没出画布时走Contained()
    {
        // 当前位置 80，往上翻 30 → 位置 50，仍在 [0, MaxPosition] 内
        var s = new ViewportState(Position: 80, MaxPosition: 100);

        var t = s.Transition(offset: -30, ViewportH);

        Assert.Equal(StitchBranch.Contained, t.Branch);
        Assert.Equal(0, t.Growth);          // 画布不变
        Assert.Equal(50, t.Next.Position);
        Assert.Equal(100, t.Next.MaxPosition); // 历史最大不变
    }

    [Fact]
    public void 向上翻恰好到零是Contained不是Prepend()
    {
        // 位置 30，往上翻 30 → 正好到 0，没出界
        var s = new ViewportState(Position: 30, MaxPosition: 50);

        var t = s.Transition(offset: -30, ViewportH);

        Assert.Equal(StitchBranch.Contained, t.Branch);
        Assert.Equal(0, t.Next.Position);
    }

    [Fact]
    public void 向上翻一行越过顶端走Prepend()
    {
        // 位置 1，往上翻 2 → -1，出界 1 行
        var s = new ViewportState(Position: 1, MaxPosition: 10);

        var t = s.Transition(offset: -2, ViewportH);

        Assert.Equal(StitchBranch.Prepend, t.Branch);
        Assert.Equal(1, t.Growth);
    }

    // ---------- Contained（往回滚但还在画布内）----------

    [Fact]
    public void 往回滚到历史范围内是Contained()
    {
        // 曾经到过 100，现在在 80，往回滚 40 → 40（仍在已知范围内）
        var s = new ViewportState(Position: 80, MaxPosition: 100);

        var t = s.Transition(offset: -40, ViewportH);

        Assert.Equal(StitchBranch.Contained, t.Branch);
        Assert.Equal(0, t.Growth);
        Assert.Equal(40, t.Next.Position);
        Assert.Equal(100, t.Next.MaxPosition);   // 历史最大保留
    }

    [Fact]
    public void 再次向下翻回到历史范围内仍是Contained()
    {
        // 位置 40，MaxPosition 100，往下翻 50 → 90（没超过历史最大）
        var s = new ViewportState(Position: 40, MaxPosition: 100);

        var t = s.Transition(offset: 50, ViewportH);

        Assert.Equal(StitchBranch.Contained, t.Branch);
        Assert.Equal(0, t.Growth);
        Assert.Equal(90, t.Next.Position);
    }

    [Fact]
    public void 再次向下翻超过历史最大才Append()
    {
        var s = new ViewportState(Position: 90, MaxPosition: 100);

        var t = s.Transition(offset: 30, ViewportH);

        Assert.Equal(StitchBranch.Append, t.Branch);
        // 超过 20 行（从 100 涨到 120）
        Assert.Equal(20, t.Growth);
    }

    // ---------- 上下交替（关键场景）----------

    [Fact]
    public void 上下交替时各分支正确切换()
    {
        var s = ViewportState.Empty;

        // 1) 向下翻 50 → Append
        var t1 = s.Transition(50, ViewportH);
        Assert.Equal(StitchBranch.Append, t1.Branch);
        s = t1.Next;

        // 2) 向上翻 20（位置 50→30，仍在范围内）→ Contained
        var t2 = s.Transition(-20, ViewportH);
        Assert.Equal(StitchBranch.Contained, t2.Branch);
        s = t2.Next;

        // 3) 继续向上翻 50（位置 30→-20）→ Prepend
        var t3 = s.Transition(-50, ViewportH);
        Assert.Equal(StitchBranch.Prepend, t3.Branch);
        s = t3.Next;

        // 4) 向下翻 30（位置 0→30，MaxPosition 已到 70）→ Contained
        var t4 = s.Transition(30, ViewportH);
        Assert.Equal(StitchBranch.Contained, t4.Branch);
        s = t4.Next;

        // 5) 再向下翻到超出历史最大 → Append
        var t5 = s.Transition(60, ViewportH);
        Assert.Equal(StitchBranch.Append, t5.Branch);
    }

    // ---------- 不变量 ----------

    [Fact]
    public void 位置永远不为负()
    {
        var s = new ViewportState(Position: 5, MaxPosition: 100);

        var t = s.Transition(-200, ViewportH);

        Assert.Equal(StitchBranch.Prepend, t.Branch);
        Assert.True(t.Next.Position >= 0, $"位置不应为负，实际 {t.Next.Position}");
    }

    [Fact]
    public void 位置永远不超过最大位置()
    {
        var s = ViewportState.Empty;

        var t = s.Transition(1000, ViewportH);

        Assert.Equal(StitchBranch.Append, t.Branch);
        Assert.True(t.Next.Position <= t.Next.MaxPosition,
            $"位置 {t.Next.Position} 不应超过最大 {t.Next.MaxPosition}");
    }

    [Fact]
    public void 最大位置单调不减()
    {
        var s = ViewportState.Empty;
        var lastMax = s.MaxPosition;

        foreach (var offset in new[] { 50, -20, -80, 30, 100, -200, 15 })
        {
            s = s.Transition(offset, ViewportH).Next;
            Assert.True(s.MaxPosition >= lastMax,
                $"MaxPosition 不应减少：{lastMax} → {s.MaxPosition}");
            lastMax = s.MaxPosition;
        }
    }

    [Fact]
    public void 每次转移的增长量等于画布应增加的行数()
    {
        var s = ViewportState.Empty;

        // 向下翻 60：画布从 100（首帧）长到 160，增长 60
        var t1 = s.Transition(60, ViewportH);
        Assert.Equal(60, t1.Growth);

        // 向上翻出 30：画布顶部加 30
        var t2 = t1.Next.Transition(-90, ViewportH);
        Assert.Equal(StitchBranch.Prepend, t2.Branch);
        Assert.Equal(30, t2.Growth);
    }

    private static void assertState(ViewportState s, long pos, long max)
    {
        Assert.Equal(pos, s.Position);
        Assert.Equal(max, s.MaxPosition);
    }
}
