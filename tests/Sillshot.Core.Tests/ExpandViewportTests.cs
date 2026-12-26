namespace Sillshot.Core.Tests;

using Xunit;

/// <summary>
/// ExpandViewport 边界语义（v1.2.5）：纵向预览窗口的翻页/clamp 规则。
/// testhost.x86 在本沙箱有进程句柄权限问题（与代码无关），改为纯 xunit 保留，
/// 供正常环境下运行。
/// </summary>
public class ExpandViewportTests
{
    [Fact]
    public void Default_Window_Is_VisibleCount()
    {
        var vp = new ExpandViewport(4);
        vp.SetLength(6);
        Assert.Equal(4, vp.Count);
        Assert.Equal(2, vp.HiddenBelow);
        Assert.Equal(0, vp.Offset);
    }

    [Fact]
    public void ScrollDown_Moves_Offset_And_Updates_Hidden()
    {
        var vp = new ExpandViewport(4);
        vp.SetLength(6);
        Assert.True(vp.ScrollBy(1));
        Assert.Equal(1, vp.Offset);
        Assert.Equal(4, vp.Count);
        Assert.Equal(1, vp.HiddenBelow);
    }

    [Fact]
    public void Scroll_Clamps_At_Bottom()
    {
        var vp = new ExpandViewport(4);
        vp.SetLength(6);
        vp.ScrollBy(1);
        vp.ScrollBy(1);              // maxStart = 6-4 = 2 → 停在 2
        Assert.Equal(2, vp.Offset);
        Assert.False(vp.ScrollBy(1)); // 已到底：返回 false（绳层冒泡横向滚动）
    }

    [Fact]
    public void ScrollUp_Clamps_At_Zero_And_Resets()
    {
        var vp = new ExpandViewport(4);
        vp.SetLength(6);
        vp.ScrollBy(1);
        Assert.True(vp.ScrollBy(-1));
        Assert.Equal(0, vp.Offset);
        Assert.False(vp.ScrollBy(-1));
        vp.Reset();
        Assert.Equal(0, vp.Offset);
    }

    [Fact]
    public void Members_Less_Than_Limit_Shows_All_No_Hidden()
    {
        var vp = new ExpandViewport(4);
        vp.SetLength(3);
        Assert.Equal(3, vp.Count);
        Assert.Equal(0, vp.HiddenBelow);
        Assert.False(vp.ScrollBy(1)); // 全可见，无页可翻
    }

    [Fact]
    public void VisibleCount_Out_Of_Range_Is_Clamped_By_Settings()
    {
        // StackExpandLimit 硬性约束：默认 4、可选 2–6
        Assert.Equal(4, StackExpandLimit.Clamp(4));
        Assert.Equal(2, StackExpandLimit.Clamp(1));
        Assert.Equal(6, StackExpandLimit.Clamp(99));
        Assert.Equal(2, StackExpandLimit.Min);
        Assert.Equal(6, StackExpandLimit.Max);
        Assert.Equal(4, StackExpandLimit.Default);
    }
}
